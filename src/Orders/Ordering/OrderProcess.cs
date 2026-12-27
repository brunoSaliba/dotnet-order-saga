using OrderSaga.Contracts;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;

namespace OrderSaga.Orders.Ordering;

/// <summary>
/// A saga: decide o próximo passo do pedido a cada resposta recebida. O Wolverine carrega a saga e o pedido,
/// chama o método e grava os dois na mesma transação. Os métodos não acessam banco nem broker.
/// </summary>
/// <remarks>
/// Mensagens podem chegar repetidas, atrasadas ou fora de ordem. Por isso cada método confere o status antes
/// de agir, e o que não se aplica é ignorado e registrado no log.
/// </remarks>
public sealed partial class OrderProcess : Saga
{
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

    public void Handle(
        [SagaIdentityFrom(nameof(StockReserved.OrderId))] StockReserved message,
        [Entity(nameof(StockReserved.OrderId), OnMissing = OnMissing.ThrowException)] Order order,
        DateTimeOffset now,
        ILogger<OrderProcess> logger)
    {
        if (Status != OrderStatus.Pending)
        {
            LogIgnored(logger, nameof(StockReserved), message.OrderId, Status);
            return;
        }

        MoveTo(OrderStatus.AwaitingPayment, order, now);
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

        MoveTo(OrderStatus.Cancelled, order, now);
        MarkCompleted();
    }

    // O pedido existe, mas a saga já terminou e foi apagada. Resposta sobre um pedido que não existe
    // é inválida: o [Entity] lança um erro antes, e ela vai para as mortas.
    public static void NotFound(
        [SagaIdentityFrom(nameof(StockReserved.OrderId))] StockReserved message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(StockReserved), message.OrderId);

    public static void NotFound(
        [SagaIdentityFrom(nameof(StockRejected.OrderId))] StockRejected message, ILogger<OrderProcess> logger) =>
        LogNotFound(logger, nameof(StockRejected), message.OrderId);

    private void MoveTo(OrderStatus status, Order order, DateTimeOffset now)
    {
        Status = status;
        order.MoveTo(status, now);
    }

    [LoggerMessage(LogLevel.Warning, "{Message} ignorada: o pedido {OrderId} está em {Status}.")]
    private static partial void LogIgnored(ILogger logger, string message, Guid orderId, OrderStatus status);

    [LoggerMessage(LogLevel.Warning, "{Message} ignorada: não há saga em andamento para o pedido {OrderId}.")]
    private static partial void LogNotFound(ILogger logger, string message, Guid orderId);
}
