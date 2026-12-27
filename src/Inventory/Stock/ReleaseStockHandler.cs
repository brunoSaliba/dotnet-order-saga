using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Inventory.Stock;

/// <summary>
/// Devolve o estoque de um pedido cancelado, uma única vez. A resposta é sempre a mesma, porque o Orders só
/// precisa saber que nada ficou reservado.
/// </summary>
public static class ReleaseStockHandler
{
    public static async Task<StockReleased> Handle(ReleaseStock message, InventoryDbContext db, CancellationToken cancellationToken)
    {
        if (message.OrderId == Guid.Empty)
        {
            throw new InvalidMessageException("ReleaseStock sem OrderId.");
        }

        // Sem reserva, a linha gravada aqui impede que um ReserveStock atrasado reserve para um pedido cancelado.
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO reservations (order_id, status) VALUES ({message.OrderId}, {nameof(ReservationStatus.Released)}) ON CONFLICT DO NOTHING",
            cancellationToken);
        if (inserted == 1)
        {
            return new StockReleased(message.OrderId);
        }

        // Duas devoluções simultâneas: a segunda espera aqui e já encontra a reserva devolvida.
        var reservation = await db.Reservations
            .FromSql($"SELECT * FROM reservations WHERE order_id = {message.OrderId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (reservation.Status == ReservationStatus.Reserved)
        {
            await db.Entry(reservation).Collection(row => row.Items).LoadAsync(cancellationToken);
            reservation.Release(await db.LockStockAsync(reservation.Items.Select(item => item.Sku), cancellationToken));
        }

        return new StockReleased(message.OrderId);
    }
}
