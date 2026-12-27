using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Inventory.Stock;

/// <summary>
/// Reserva o estoque de um pedido. O Wolverine abre a transação antes do handler e grava nela a baixa,
/// a reserva e a resposta.
/// </summary>
public static class ReserveStockHandler
{
    public static async Task<object> Handle(ReserveStock message, InventoryDbContext db, CancellationToken cancellationToken)
    {
        Validate(message);

        // Dois comandos simultâneos do mesmo pedido: o segundo espera aqui até o primeiro terminar.
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO reservations (order_id, status) VALUES ({message.OrderId}, {nameof(ReservationStatus.Rejected)}) ON CONFLICT DO NOTHING",
            cancellationToken);
        var reservation = await db.Reservations.SingleAsync(row => row.OrderId == message.OrderId, cancellationToken);
        if (inserted == 0)
        {
            return reservation.ToReply();
        }

        // Travar sempre na mesma ordem evita que dois pedidos com os mesmos itens esperem um pelo outro.
        var skus = message.Items.Select(item => item.Sku).ToArray();
        var stock = await db.StockItems
            .FromSql($"SELECT * FROM stock_items WHERE sku = ANY ({skus}) ORDER BY sku FOR UPDATE")
            .ToDictionaryAsync(item => item.Sku, cancellationToken);
        reservation.Decide(message.Items, stock);

        return reservation.ToReply();
    }

    // A fila é uma fronteira: o conteúdo é conferido aqui, mesmo que o Orders já o tenha validado.
    private static void Validate(ReserveStock message)
    {
        if (message.OrderId == Guid.Empty)
        {
            throw new InvalidMessageException("ReserveStock sem OrderId.");
        }

        if (message.Items is not { Count: >= 1 and <= OrderLimits.MaxItems }
            || message.Items.Any(IsInvalid)
            || message.Items.DistinctBy(item => item.Sku).Count() != message.Items.Count)
        {
            throw new InvalidMessageException($"ReserveStock do pedido {message.OrderId} com itens inválidos.");
        }
    }

    private static bool IsInvalid(StockRequest? item) =>
        item is null
        || item.Sku is not { Length: >= 1 and <= OrderLimits.MaxSkuLength }
        || item.Quantity is < 1 or > OrderLimits.MaxQuantity;
}
