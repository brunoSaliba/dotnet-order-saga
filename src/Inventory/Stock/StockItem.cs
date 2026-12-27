namespace OrderSaga.Inventory.Stock;

public sealed class StockItem(string sku, int available)
{
    public string Sku { get; private set; } = sku;

    public int Available { get; private set; } = available;

    public bool Has(int quantity) => Available >= quantity;

    public void Take(int quantity)
    {
        if (!Has(quantity))
        {
            throw new InvalidOperationException($"Saldo insuficiente de {Sku}.");
        }

        Available -= quantity;
    }

    public void Return(int quantity) => Available += quantity;
}
