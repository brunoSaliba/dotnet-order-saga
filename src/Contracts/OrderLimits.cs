namespace OrderSaga.Contracts;

/// <summary>
/// Os limites de um pedido. A API e o Inventory conferem os mesmos: a fila também é uma fronteira.
/// </summary>
public static class OrderLimits
{
    public const int MaxItems = 20;
    public const int MaxQuantity = 100;
    public const int MaxSkuLength = 32;
}
