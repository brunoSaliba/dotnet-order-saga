using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.Orders.Ordering;

/// <param name="Count">Quantos pedidos estão no status.</param>
/// <param name="OldestSeconds">Há quanto tempo o mais antigo deles está no status.</param>
public sealed record StatusSample(long Count, double OldestSeconds);

/// <summary>Quantos pedidos há em cada status e há quanto tempo o mais parado espera.</summary>
public sealed class OrderMetrics : DatabaseSampler<OrdersDbContext, IReadOnlyDictionary<OrderStatus, StatusSample>>
{
    // As faixas padrão começam em 5 segundos. Quase todo pedido cairia na primeira, e os percentis seriam inventados.
    private static readonly Histogram<double> Duration = ServiceMeter.Instance.CreateHistogram(
        "order_saga.order.duration",
        unit: "s",
        description: "Do aceite ao fim do pedido",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120, 300, 600],
        });

    private static readonly OrderStatus[] OpenStatuses = [OrderStatus.Pending, OrderStatus.AwaitingPayment, OrderStatus.Cancelling];

    private readonly TimeProvider _clock;

    public OrderMetrics(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OrderMetrics> logger)
        : base(scopes, logger)
    {
        _clock = clock;
        ServiceMeter.Instance.CreateObservableGauge(
            "order_saga.orders",
            () => Measure(Enum.GetValues<OrderStatus>(), sample => sample.Count),
            description: "Pedidos por status");
        ServiceMeter.Instance.CreateObservableGauge(
            "order_saga.orders.oldest_in_status",
            () => Measure(OpenStatuses, sample => sample.OldestSeconds),
            unit: "s",
            description: "Há quanto tempo o pedido aberto mais parado está no mesmo status");
    }

    /// <summary>
    /// Registra um pedido encerrado. Acontece antes de a transação confirmar: se ela for desfeita e repetida, o pedido
    /// conta duas vezes, o que um gráfico tolera.
    /// </summary>
    public static void RecordEnd(OrderStatus status, TimeSpan duration) =>
        Duration.Record(duration.TotalSeconds, StatusTag(status));

    protected override async Task<IReadOnlyDictionary<OrderStatus, StatusSample>> ReadAsync(
        OrdersDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.Orders
            .GroupBy(order => order.Status)
            .Select(group => new { Status = group.Key, Count = group.LongCount(), Oldest = group.Min(order => order.StatusChangedAt) })
            .ToListAsync(cancellationToken);
        var now = _clock.GetUtcNow();

        return rows.ToDictionary(row => row.Status, row => new StatusSample(row.Count, Math.Max(0, (now - row.Oldest).TotalSeconds)));
    }

    // Um status sem pedidos publica zero. Se sumisse, o painel repetiria o último valor por alguns minutos.
    private IEnumerable<Measurement<double>> Measure(IEnumerable<OrderStatus> statuses, Func<StatusSample, double> value)
    {
        var latest = Latest;

        return statuses.Select(status => new Measurement<double>(
            latest is null ? double.NaN : latest.TryGetValue(status, out var sample) ? value(sample) : 0, StatusTag(status)));
    }

    private static KeyValuePair<string, object?> StatusTag(OrderStatus status) => new("status", status.ToString());
}
