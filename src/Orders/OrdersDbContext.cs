using Microsoft.EntityFrameworkCore;
using OrderSaga.Contracts;
using OrderSaga.Orders.Ordering;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Orders;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    /// <summary>A restrição que impede dois pedidos com a mesma chave.</summary>
    public const string IdempotencyKeyConstraint = "pk_idempotency_keys";

    private const int StatusLength = 32;

    public DbSet<Product> Products => Set<Product>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderProcess> OrderSagas => Set<OrderProcess>();

    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>(product =>
        {
            product.ToTable("products");
            product.HasKey(row => row.Sku);
            product.Property(row => row.Sku).HasMaxLength(OrderLimits.MaxSkuLength);
            product.Property(row => row.Name).HasMaxLength(100);
            product.Property(row => row.Price).HasPrecision(10, 2);
            product.HasData(
                new Product("CADERNO-96", "Caderno pautado, 96 folhas", 18.90m),
                new Product("CANETA-AZUL", "Caneta esferográfica azul", 2.50m),
                new Product("LAPIS-HB", "Lápis preto HB", 1.75m),
                new Product("MARCA-TEXTO", "Marca-texto amarelo", 6.40m),
                new Product("REGUA-30CM", "Régua de 30 cm", 4.30m));
        });

        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(row => row.Id).ValueGeneratedNever();
            order.Property(row => row.Status).HasConversion<string>().HasMaxLength(StatusLength);
            order.Property(row => row.Total).HasPrecision(12, 2);
            order.HasIndex(row => new { row.Status, row.StatusChangedAt });
            order.HasMany(row => row.Items).WithOne().HasForeignKey("OrderId").IsRequired();
            order.HasMany(row => row.Timeline).WithOne().HasForeignKey("OrderId").IsRequired();
        });

        modelBuilder.Entity<OrderItem>(item =>
        {
            item.ToTable("order_items");
            item.Property(row => row.Sku).HasMaxLength(OrderLimits.MaxSkuLength);
            item.Property(row => row.UnitPrice).HasPrecision(10, 2);
        });

        modelBuilder.Entity<TimelineEntry>(entry =>
        {
            entry.ToTable("order_timeline");
            entry.Property(row => row.Status).HasConversion<string>().HasMaxLength(StatusLength);
        });

        modelBuilder.Entity<OrderProcess>(saga =>
        {
            saga.ToTable("order_sagas");
            saga.Property(row => row.Id).ValueGeneratedNever();
            saga.Property(row => row.Status).HasConversion<string>().HasMaxLength(StatusLength);
            // Duas respostas simultâneas do mesmo pedido: a segunda a gravar falha e tenta de novo.
            saga.Property(row => row.Version).IsConcurrencyToken();
            // O Wolverine muda LastModified a cada mensagem. Se fosse gravado, até uma resposta ignorada mudaria a
            // versão, e várias repetidas ao mesmo tempo entrariam em conflito sem motivo.
            saga.Ignore(row => row.LastModified);
            // Só serve para sagas mantidas depois de concluídas, e as deste projeto são apagadas.
            saga.Ignore(row => row.CompletedAt);
        });

        modelBuilder.Entity<IdempotencyKey>(key =>
        {
            key.ToTable("idempotency_keys");
            key.HasKey(row => row.Key).HasName(IdempotencyKeyConstraint);
            key.Property(row => row.Key).HasMaxLength(64);
            key.Property(row => row.RequestHash).HasMaxLength(64);
            key.HasOne<Order>().WithMany().HasForeignKey(row => row.OrderId);
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
