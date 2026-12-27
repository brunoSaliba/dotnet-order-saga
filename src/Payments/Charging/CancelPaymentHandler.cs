using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;

namespace OrderSaga.Payments.Charging;

/// <summary>
/// Desfaz a cobrança de um pedido. Nunca pergunta antes se houve cobrança: ela pode estar acontecendo agora, e o
/// gateway é quem sabe. A anulação estorna o que houver e bloqueia a chave para uma cobrança atrasada.
/// </summary>
public static class CancelPaymentHandler
{
    [NonTransactional]
    public static async Task Handle(
        CancelPayment message, IDbContextOutbox<PaymentsDbContext> outbox, GatewayClient gateway, CancellationToken cancellationToken)
    {
        if (message.OrderId == Guid.Empty)
        {
            throw new InvalidMessageException("CancelPayment sem OrderId.");
        }

        var db = outbox.DbContext;

        await using (await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO payments (order_id, status) VALUES ({message.OrderId}, {nameof(PaymentStatus.Cancelling)}) ON CONFLICT DO NOTHING",
                cancellationToken);
            var payment = await db.LockPaymentAsync(message.OrderId, cancellationToken);
            if (payment.Status == PaymentStatus.Cancelled)
            {
                await ReplyAsync(outbox, message.OrderId, cancellationToken);
                return;
            }

            payment.MoveTo(PaymentStatus.Cancelling);
            await db.SaveChangesAsync(cancellationToken);
            await db.Database.CommitTransactionAsync(cancellationToken);
        }

        await gateway.VoidAsync(message.OrderId, cancellationToken);

        await using (await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var payment = await db.LockPaymentAsync(message.OrderId, cancellationToken);
            payment.MoveTo(PaymentStatus.Cancelled);
            await ReplyAsync(outbox, message.OrderId, cancellationToken);
        }
    }

    // Grava a resposta no outbox e confirma a transação aberta, com o status e a resposta juntos.
    private static async Task ReplyAsync(IDbContextOutbox<PaymentsDbContext> outbox, Guid orderId, CancellationToken cancellationToken)
    {
        await outbox.PublishAsync(new PaymentCancelled(orderId));
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
    }
}
