using Microsoft.EntityFrameworkCore;
using OrderSaga.FakeGateway.Charging;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.FakeGateway;

public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options)
{
    public DbSet<Charge> Charges => Set<Charge>();

    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    /// <summary>Lê a linha da chave e a trava até o fim da transação.</summary>
    public Task<Charge> LockChargeAsync(Guid key, CancellationToken cancellationToken) =>
        Charges.FromSql($"SELECT * FROM charges WHERE key = {key} FOR UPDATE").SingleAsync(cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Charge>(charge =>
        {
            charge.ToTable("charges");
            charge.HasKey(row => row.Key);
            charge.Property(row => row.Key).ValueGeneratedNever();
            charge.Property(row => row.Amount).HasPrecision(12, 2);
            charge.Property(row => row.Status).HasConversion<string>().HasMaxLength(16);
        });

        modelBuilder.Entity<LedgerEntry>(entry =>
        {
            entry.ToTable("ledger_entries");
            entry.Property(row => row.Type).HasConversion<string>().HasMaxLength(16);
            entry.Property(row => row.Amount).HasPrecision(12, 2);
            entry.HasOne<Charge>().WithMany().HasForeignKey(row => row.ChargeKey);
            // A última barreira contra cobrar ou estornar duas vezes, se o código errar.
            entry.HasIndex(row => new { row.ChargeKey, row.Type }).IsUnique();
        });

        modelBuilder.UseSnakeCaseNames();
    }
}
