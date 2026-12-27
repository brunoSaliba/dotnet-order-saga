using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;
using Wolverine;
using Wolverine.RabbitMQ;

namespace OrderSaga.Orders.Ordering;

/// <summary>
/// Confere, antes de cada mensagem, se ela chegou pela fila de quem pode enviá-la. Sem isso, o Inventory poderia
/// aprovar um pagamento.
/// </summary>
/// <remarks>
/// O RabbitMQ garante quem publica em cada fila. O destino é a fila em que o Wolverine recebeu a mensagem, e não algo
/// escrito por quem envia, como o campo <c>Source</c>. Ele é gravado com a mensagem e vale também nas novas tentativas.
/// </remarks>
public static class MessageOrigin
{
    private static readonly Uri StockEvents = RabbitMqEndpointUri.Queue(Topology.StockEvents);
    private static readonly Uri PaymentEvents = RabbitMqEndpointUri.Queue(Topology.PaymentEvents);

    public static void Before(Envelope envelope)
    {
        var accepted = envelope.Message switch
        {
            StockReserved or StockRejected or StockReleased => envelope.Destination == StockEvents,
            PaymentApproved or PaymentDeclined or PaymentCancelled => envelope.Destination == PaymentEvents,
            OrderDeadline or CancellationReminder => envelope.Destination?.Scheme == "local",
            _ => false,
        };
        if (!accepted)
        {
            throw new InvalidMessageException($"{envelope.Message?.GetType().Name} não é aceita em {envelope.Destination}.");
        }
    }
}
