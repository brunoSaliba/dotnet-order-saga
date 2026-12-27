using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;

namespace OrderSaga.Orders.Ordering;

/// <summary>
/// A saga: decide o próximo passo do pedido a cada resposta recebida. O Wolverine carrega a saga e o pedido,
/// chama o método e grava os dois, com as mensagens devolvidas, na mesma transação. Os métodos não acessam
/// banco nem broker.
/// </summary>
/// <remarks>
/// Mensagens podem chegar repetidas, atrasadas ou fora de ordem. Por isso cada método confere o status antes
/// de agir, e o que não se aplica é ignorado e registrado no log.
/// </remarks>
public sealed partial class OrderProcess : Saga
{
    /// <summary>Quanto esperar antes de cada lembrete do cancelamento. O último intervalo se repete.</summary>
    private static readonly TimeSpan[] ReminderWaits =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    private static readonly TimeSpan[] TimerRetryWaits =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)];

    // O Wolverine e o EF criam a saga por reflexão.
    public OrderProcess()
    {
    }

    public OrderProcess(Order order)
    {
        Id = order.Id;
        Status = order.Status;
    }

    public Guid Id { get; set; }

    public OrderStatus Status { get; set; }

    /// <summary>A devolução do estoque foi pedida e ainda não foi confirmada.</summary>
    public bool StockReleasePending { get; set; }

    /// <summary>O cancelamento do pagamento foi pedido e ainda não foi confirmado.</summary>
    public bool PaymentCancellationPending { get; set; }

    /// <summary>O número do último lembrete agendado. Um lembrete com outro número é antigo ou repetido.</summary>
    public int LastReminder { get; set; }

    /// <summary>
    /// Nada recria um prazo ou um lembrete perdido, então os dois são tentados até dar certo. As exceções são
    /// as mensagens que nunca serão aceitas.
    /// </summary>
    public static void Configure(HandlerChain chain)
    {
        if (chain.MessageType != typeof(OrderDeadline) && chain.MessageType != typeof(CancellationReminder))
        {
            return;
        }

        chain.OnException<InvalidMessageException>().MoveToErrorQueue();
        chain.OnException<RequiredDataMissingException>().MoveToErrorQueue();
        chain.OnAnyException().ScheduleRetryIndefinitely(TimerRetryWaits);
    }

    public ChargePayment? Handle(
        [SagaIdentityFrom(nameof(StockReserved.OrderId))] StockReserved message,
        [Entity(nameof(StockReserved.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.Pending)
        {
            LogIgnored(logger, nameof(StockReserved), message.OrderId, Status);
            return null;
        }

        MoveTo(OrderStatus.AwaitingPayment, order, now);

        return new ChargePayment(order.Id, order.Total);
    }

    public void Handle(
        [SagaIdentityFrom(nameof(StockRejected.OrderId))] StockRejected message,
        [Entity(nameof(StockRejected.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.Pending)
        {
            LogIgnored(logger, nameof(StockRejected), message.OrderId, Status);
            return;
        }

        End(OrderStatus.Cancelled, order, now);
    }

    public void Handle(
        [SagaIdentityFrom(nameof(PaymentApproved.OrderId))] PaymentApproved message,
        [Entity(nameof(PaymentApproved.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.AwaitingPayment)
        {
            LogIgnored(logger, nameof(PaymentApproved), message.OrderId, Status);
            return;
        }

        End(OrderStatus.Confirmed, order, now);
    }

    public OutgoingMessages Handle(
        [SagaIdentityFrom(nameof(PaymentDeclined.OrderId))] PaymentDeclined message,
        [Entity(nameof(PaymentDeclined.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.AwaitingPayment)
        {
            LogIgnored(logger, nameof(PaymentDeclined), message.OrderId, Status);
            return [];
        }

        // Um pagamento recusado não reteve valor: só falta devolver o estoque.
        return StartCancelling(order, now, cancelPayment: false);
    }

    public OutgoingMessages Handle(
        [SagaIdentityFrom(nameof(OrderDeadline.OrderId))] OrderDeadline message,
        [Entity(nameof(OrderDeadline.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status is not (OrderStatus.Pending or OrderStatus.AwaitingPayment))
        {
            LogIgnored(logger, nameof(OrderDeadline), message.OrderId, Status);
            return [];
        }

        // Daqui não dá para saber se a reserva ou a cobrança aconteceram. Pedir para desfazer as duas é seguro:
        // o Inventory e o Payments aceitam o pedido mesmo sem ter nada a desfazer.
        return StartCancelling(order, now, cancelPayment: true);
    }

    public void Handle(
        [SagaIdentityFrom(nameof(StockReleased.OrderId))] StockReleased message,
        [Entity(nameof(StockReleased.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (!StockReleasePending)
        {
            LogIgnored(logger, nameof(StockReleased), message.OrderId, Status);
            return;
        }

        StockReleasePending = false;
        EndIfAllConfirmed(order, now);
    }

    public void Handle(
        [SagaIdentityFrom(nameof(PaymentCancelled.OrderId))] PaymentCancelled message,
        [Entity(nameof(PaymentCancelled.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (!PaymentCancellationPending)
        {
            LogIgnored(logger, nameof(PaymentCancelled), message.OrderId, Status);
            return;
        }

        PaymentCancellationPending = false;
        EndIfAllConfirmed(order, now);
    }

    public OutgoingMessages Handle(
        [SagaIdentityFrom(nameof(CancellationReminder.OrderId))] CancellationReminder message, ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.Cancelling || message.Number != LastReminder)
        {
            LogIgnored(logger, nameof(CancellationReminder), message.OrderId, Status);
            return [];
        }

        LogStillCancelling(logger, message.OrderId, message.Number);

        return RequestPendingConfirmations();
    }

    // O pedido existe, mas a saga já terminou e foi apagada. Resposta sobre um pedido que não existe
    // é inválida: o [Entity] lança um erro antes, e ela vai para as mortas.
    public static void NotFound(
        [SagaIdentityFrom(nameof(StockReserved.OrderId))] StockReserved message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(StockReserved), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(StockRejected.OrderId))] StockRejected message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(StockRejected), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(PaymentApproved.OrderId))] PaymentApproved message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(PaymentApproved), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(PaymentDeclined.OrderId))] PaymentDeclined message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(PaymentDeclined), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(StockReleased.OrderId))] StockReleased message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(StockReleased), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(PaymentCancelled.OrderId))] PaymentCancelled message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(PaymentCancelled), message.OrderId);

    // O caso normal: todo pedido encerrado a tempo ainda recebe o seu prazo, e às vezes um lembrete.
    public static void NotFound([SagaIdentityFrom(nameof(OrderDeadline.OrderId))] OrderDeadline message)
    {
    }

    public static void NotFound([SagaIdentityFrom(nameof(CancellationReminder.OrderId))] CancellationReminder message)
    {
    }

    private OutgoingMessages StartCancelling(Order order, DateTimeOffset now, bool cancelPayment)
    {
        MoveTo(OrderStatus.Cancelling, order, now);
        StockReleasePending = true;
        PaymentCancellationPending = cancelPayment;

        return RequestPendingConfirmations();
    }

    /// <summary>Pede o que ainda não foi confirmado e agenda o lembrete que vai conferir de novo.</summary>
    private OutgoingMessages RequestPendingConfirmations()
    {
        var messages = new OutgoingMessages();
        if (StockReleasePending)
        {
            messages.Add(new ReleaseStock(Id));
        }

        if (PaymentCancellationPending)
        {
            messages.Add(new CancelPayment(Id));
        }

        var wait = ReminderWaits[Math.Min(LastReminder, ReminderWaits.Length - 1)];
        LastReminder++;
        messages.Delay(new CancellationReminder(Id, LastReminder), wait);

        return messages;
    }

    private void EndIfAllConfirmed(Order order, DateTimeOffset now)
    {
        if (!StockReleasePending && !PaymentCancellationPending)
        {
            End(OrderStatus.Cancelled, order, now);
        }
    }

    private void End(OrderStatus status, Order order, DateTimeOffset now)
    {
        MoveTo(status, order, now);
        MarkCompleted();
        OrderMetrics.RecordEnd(status, now - order.CreatedAt);
    }

    private void MoveTo(OrderStatus status, Order order, DateTimeOffset now)
    {
        Status = status;
        order.MoveTo(status, now);
    }

    [LoggerMessage(LogLevel.Warning, "{Message} ignorada: o pedido {OrderId} está em {Status}.")]
    private static partial void LogIgnored(ILogger logger, string message, Guid orderId, OrderStatus status);

    [LoggerMessage(LogLevel.Warning, "{Message} ignorada: não há saga em andamento para o pedido {OrderId}.")]
    private static partial void LogNotFound(ILogger logger, string message, Guid orderId);

    [LoggerMessage(LogLevel.Warning, "O cancelamento do pedido {OrderId} ainda não terminou. Lembrete {Number}: pedindo de novo.")]
    private static partial void LogStillCancelling(ILogger logger, Guid orderId, int number);
}
