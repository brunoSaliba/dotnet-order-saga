using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace OrderSaga.Payments.Charging;

/// <summary>
/// Cobra um pedido, no máximo uma vez. São duas transações curtas, com a chamada ao gateway entre elas: a primeira
/// registra a intenção, e a segunda, o resultado. Se o serviço cair no meio, a mensagem volta e a mesma chave traz o
/// resultado do que já foi cobrado.
/// </summary>
public static partial class ChargePaymentHandler
{
    private static readonly TimeSpan[] RetryWaits = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    /// <summary>
    /// A cobrança é tentada até ter um resultado ou até o cancelamento do pedido mudar a linha, o que a próxima
    /// tentativa percebe. O último intervalo se repete.
    /// </summary>
    /// <remarks>
    /// As falhas do banco entram na mesma regra porque o Wolverine conta as tentativas da mensagem, e não as de cada
    /// erro: depois de alguns minutos sem gateway, a regra geral delas já estaria esgotada e mataria a cobrança.
    /// </remarks>
    public static void Configure(HandlerChain chain) =>
        chain.OnException(
                error => error is UnknownGatewayResultException || FailurePolicies.IsTemporaryDatabaseFailure(error)
                    || FailurePolicies.IsConcurrencyConflict(error),
                "Resultado desconhecido ou falha temporária do banco")
            .ScheduleRetryIndefinitely(RetryWaits)
            .WithBoundedJitter(0.25);

    // Sem a transação automática, que ficaria aberta durante a chamada HTTP.
    [NonTransactional]
    public static async Task Handle(
        ChargePayment message,
        IDbContextOutbox<PaymentsDbContext> outbox,
        GatewayClient gateway,
        ILogger<Payment> logger,
        CancellationToken cancellationToken)
    {
        Validate(message);
        var db = outbox.DbContext;

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO payments (order_id, amount, status) VALUES ({message.OrderId}, {message.Amount}, {nameof(PaymentStatus.Pending)}) ON CONFLICT DO NOTHING",
                cancellationToken);
            var payment = await db.LockPaymentAsync(message.OrderId, cancellationToken);

            // O status vem antes do valor: um cancelamento que chegou primeiro criou a linha sem valor.
            if (payment.Status is PaymentStatus.Cancelling or PaymentStatus.Cancelled)
            {
                LogIgnored(logger, message.OrderId, payment.Status);
                return;
            }

            if (payment.Amount != message.Amount)
            {
                throw new InvalidMessageException($"ChargePayment do pedido {message.OrderId} com valor diferente do já registrado.");
            }

            if (payment.Status != PaymentStatus.Pending)
            {
                await ReplyAsync(outbox, payment, cancellationToken);
                return;
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var result = await gateway.ChargeAsync(message.OrderId, message.Amount, cancellationToken);

        await using (await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var payment = await db.LockPaymentAsync(message.OrderId, cancellationToken);
            if (payment.Status != PaymentStatus.Pending)
            {
                // Um cancelamento, ou uma cópia desta mensagem, decidiu durante a chamada. Quem mudou a linha responde,
                // e a anulação no gateway estorna o que tiver sido cobrado.
                LogDiscarded(logger, message.OrderId, result, payment.Status);
                return;
            }

            payment.MoveTo(result switch
            {
                GatewayResult.Approved => PaymentStatus.Approved,
                GatewayResult.Declined => PaymentStatus.Declined,
                _ => throw new UnknownGatewayResultException($"O gateway respondeu {result} a uma cobrança que ninguém anulou."),
            });
            await ReplyAsync(outbox, payment, cancellationToken);
        }
    }

    // Grava a resposta no outbox e confirma a transação aberta, com o status e a resposta juntos.
    private static async Task ReplyAsync(
        IDbContextOutbox<PaymentsDbContext> outbox, Payment payment, CancellationToken cancellationToken)
    {
        await outbox.PublishAsync<object>(payment.Status == PaymentStatus.Approved
            ? new PaymentApproved(payment.OrderId)
            : new PaymentDeclined(payment.OrderId));
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
    }

    // A fila é uma fronteira. Mais de duas casas seriam arredondadas ao gravar, e a repetição pareceria ter outro valor.
    private static void Validate(ChargePayment message)
    {
        if (message.OrderId == Guid.Empty)
        {
            throw new InvalidMessageException("ChargePayment sem OrderId.");
        }

        if (message.Amount is <= 0 or >= 10_000_000_000m || decimal.Round(message.Amount, 2) != message.Amount)
        {
            throw new InvalidMessageException($"ChargePayment do pedido {message.OrderId} com valor inválido.");
        }
    }

    [LoggerMessage(LogLevel.Warning, "ChargePayment ignorada: o pagamento do pedido {OrderId} está em {Status}.")]
    private static partial void LogIgnored(ILogger logger, Guid orderId, PaymentStatus status);

    [LoggerMessage(LogLevel.Warning, "Resultado {Result} do pedido {OrderId} descartado: o pagamento já está em {Status}.")]
    private static partial void LogDiscarded(ILogger logger, Guid orderId, GatewayResult result, PaymentStatus status);
}
