using Microsoft.EntityFrameworkCore;
using OrderSaga.Payments.Charging;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Payments;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();

    /// <summary>Lê o pagamento e o trava até o fim da transação.</summary>
    public async Task<Payment> LockPaymentAsync(Guid orderId, CancellationToken cancellationToken)
    {
        // Sem isto, o EF devolveria os valores lidos antes da chamada ao gateway, e não os do banco.
        ChangeTracker.Clear();

        return await Payments
            .FromSql($"SELECT * FROM payments WHERE order_id = {orderId} FOR UPDATE")
            .SingleAsync(cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(payment =>
        {
            payment.ToTable("payments");
            payment.HasKey(row => row.OrderId);
            payment.Property(row => row.OrderId).ValueGeneratedNever();
            payment.Property(row => row.Amount).HasPrecision(12, 2);
            payment.Property(row => row.Status).HasConversion<string>().HasMaxLength(16);
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
