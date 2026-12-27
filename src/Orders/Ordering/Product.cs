namespace OrderSaga.Orders.Ordering;

public sealed class Product(string sku, string name, decimal price)
{
    public string Sku { get; private set; } = sku;

    public string Name { get; private set; } = name;

    public decimal Price { get; private set; } = price;
}
