using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrderSaga.Orders;
using OrderSaga.Orders.Ordering;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A11, a parte dos números: as métricas dizem o mesmo que o banco.</summary>
public sealed class MetricsTests
{
    private readonly ConcurrentDictionary<(string Metric, string? Status), double> _values = new();

    [Fact]
    public async Task Gauges_match_the_database_and_lose_their_value_when_it_fails()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        foreach (var (status, minutes) in new[] { ("Pending", 3), ("Pending", 8), ("Cancelling", 0), ("Confirmed", 30) })
        {
            // Todos criados há uma hora: o que conta é o tempo no status, e não a idade do pedido.
            await infrastructure.ExecuteAsync("orders", $"""
                INSERT INTO orders (id, status, total, created_at, status_changed_at)
                VALUES ({Guid.NewGuid()}, {status}, 10, now() - interval '1 hour', now() - {TimeSpan.FromMinutes(minutes)})
                """);
        }

        await infrastructure.ExecuteAsync("orders", $"""
            INSERT INTO wolverine.wolverine_dead_letters (id, body, message_type, received_at)
            VALUES ({Guid.NewGuid()}, ''::bytea, 'teste', 'teste')
            """);
        await using var services = Services(infrastructure.RuntimeSettings("Orders"));
        using var listener = Listen();
        var samplers = services.GetServices<IHostedService>().ToList();
        await Task.WhenAll(samplers.Select(sampler => sampler.StartAsync(TestContext.Current.CancellationToken)));

        await WaitAsync(listener, () => _values.Count == 9 && _values.Values.All(double.IsFinite), "As métricas não foram lidas.");
        Assert.Equal(
            [("AwaitingPayment", 0), ("Cancelled", 0), ("Cancelling", 1), ("Confirmed", 1), ("Pending", 2)], ValuesOf("order_saga.orders"));
        Assert.Collection(
            ValuesOf("order_saga.orders.oldest_in_status"),
            awaiting => Assert.Equal(("AwaitingPayment", 0), awaiting),
            cancelling => Assert.InRange(cancelling.Value, 0, 120),
            pending => Assert.InRange(pending.Value, 480, 600));
        Assert.Equal([(null, 1)], ValuesOf("order_saga.dead_letters"));

        await infrastructure.ExecuteAsync("orders", $"REVOKE SELECT ON orders, wolverine.wolverine_dead_letters FROM orders_app", role: "owner");
        // A próxima leitura vem em até 15 segundos.
        await WaitAsync(listener, () => _values.Values.All(double.IsNaN), "As métricas repetiram um valor antigo.");

        await Task.WhenAll(samplers.Select(sampler => sampler.StopAsync(TestContext.Current.CancellationToken)));
    }

    private static ServiceProvider Services(Dictionary<string, string> settings)
    {
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = settings["Database:Host"],
            Port = int.Parse(settings["Database:Port"], null),
            Database = settings["Database:Name"],
            Username = settings["Database:Username"],
            Password = settings["Database:Password"],
            Pooling = false,
        }.ConnectionString;

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connection))
            .AddHostedService<OrderMetrics>()
            .AddHostedService<DeadLetterMetrics<OrdersDbContext>>()
            .BuildServiceProvider();
    }

    private MeterListener Listen()
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == ServiceMeter.Name && instrument.IsObservable)
                {
                    current.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            _values[(instrument.Name, tags.Length == 0 ? null : (string)tags[0].Value!)] = value);
        listener.Start();

        return listener;
    }

    private static Task WaitAsync(MeterListener listener, Func<bool> condition, string failure) => Eventually.TrueAsync(
        () =>
        {
            listener.RecordObservableInstruments();
            return Task.FromResult(condition());
        },
        () => failure);

    private IEnumerable<(string? Status, double Value)> ValuesOf(string metric) => _values
        .Where(value => value.Key.Metric == metric)
        .Select(value => (value.Key.Status, value.Value))
        .OrderBy(value => value.Status, StringComparer.Ordinal);
}
