namespace OrderSaga.Orders.Ordering;

/// <summary>Liga a chave enviada pelo cliente ao pedido criado com ela e ao conteúdo daquele pedido.</summary>
public sealed class IdempotencyKey(string key, string requestHash, Guid orderId)
{
    public string Key { get; private set; } = key;

    public string RequestHash { get; private set; } = requestHash;

    public Guid OrderId { get; private set; } = orderId;
}
