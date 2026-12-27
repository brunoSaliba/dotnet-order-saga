using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.Inventory.Stock;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Inventory;

public sealed class InventoryDbContext(DbContextOptions<InventoryDbContext> options) : DbContext(options)
{
    public DbSet<StockItem> StockItems => Set<StockItem>();

    public DbSet<Reservation> Reservations => Set<Reservation>();

    /// <summary>Lê os produtos e os trava até o fim da transação.</summary>
    /// <remarks>Travar sempre na mesma ordem evita que dois pedidos com os mesmos itens esperem um pelo outro.</remarks>
    public Task<Dictionary<string, StockItem>> LockStockAsync(IEnumerable<string> skus, CancellationToken cancellationToken) =>
        StockItems
            .FromSql($"SELECT * FROM stock_items WHERE sku = ANY ({skus.ToArray()}) ORDER BY sku FOR UPDATE")
            .ToDictionaryAsync(item => item.Sku, cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StockItem>(item =>
        {
            // A última barreira contra saldo negativo, se o código errar.
            item.ToTable("stock_items", table => table.HasCheckConstraint("ck_stock_items_available", "available >= 0"));
            item.HasKey(row => row.Sku);
            item.Property(row => row.Sku).HasMaxLength(OrderLimits.MaxSkuLength);
            item.HasData(
                new StockItem("CADERNO-96", 500),
                new StockItem("CANETA-AZUL", 2000),
                new StockItem("LAPIS-HB", 2000),
                new StockItem("MARCA-TEXTO", 300),
                new StockItem("REGUA-30CM", 5));
        });

        modelBuilder.Entity<Reservation>(reservation =>
        {
            reservation.ToTable("reservations");
            reservation.HasKey(row => row.OrderId);
            reservation.Property(row => row.OrderId).ValueGeneratedNever();
            reservation.Property(row => row.Status).HasConversion<string>().HasMaxLength(16);
            reservation.HasMany(row => row.Items).WithOne().HasForeignKey("OrderId").IsRequired();
        });

        modelBuilder.Entity<ReservationItem>(item =>
        {
            item.ToTable("reservation_items");
            item.Property(row => row.Sku).HasMaxLength(OrderLimits.MaxSkuLength);
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
