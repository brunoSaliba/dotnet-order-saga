using System.Net;
using System.Text.RegularExpressions;
using Npgsql;
using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>
/// Critério A15: o Payments perde o banco, e o RabbitMQ cai e volta enquanto isso. Sem o <c>ListenerWatchdog</c>, parte
/// das mensagens ficaria presa em consumidores que o Wolverine esqueceu.
/// </summary>
public sealed class DoubleOutageTests
{
    [Fact]
    public async Task Every_charge_ends_after_the_database_and_the_broker_return()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var gateway = await ServiceProcess.StartAsync("FakeGateway", infrastructure.RuntimeSettings("FakeGateway"));
        var settings = infrastructure.RuntimeSettings("Payments");
        settings["Gateway:Url"] = gateway.Client.BaseAddress!.ToString();
        await using var payments = await ServiceProcess.StartAsync("Payments", settings);

        await using (await UnstableDatabase.StartAsync(infrastructure, "payments"))
        {
            await UnstableDatabase.SendChargesAsync(infrastructure);
            await payments.WaitForOutputAsync("Paused listener");
            await infrastructure.Broker.StopAsync(TestContext.Current.CancellationToken);
            await payments.WaitForOutputAsync("Unable to open a Rabbit MQ channel");
            Assert.False(payments.HasExited, "O serviço não deveria se encerrar com o RabbitMQ fora: ele não conseguiria iniciar.");

            await infrastructure.Broker.StartAsync(TestContext.Current.CancellationToken);
            // Sem a proteção, o processo segue de pé e desiste das mensagens que não consegue gravar nem devolver.
            await payments.WaitForOutputAsync("Discarding message", after: payments.OutputLines, orExit: true);
        }

        // Aqui o teste faz o papel do Compose, que inicia de novo quem saiu. O encerramento é cortado aos 30 segundos.
        await using var restarted = await payments.WaitForExitAsync(TimeSpan.FromSeconds(45))
            ? await ServiceProcess.StartAsync("Payments", settings)
            : null;
        await UnstableDatabase.WaitForChargesAsync(infrastructure);
        if (payments.HasExited)
        {
            Assert.NotEqual(0, payments.ExitCode);
        }
    }
}

/// <summary>Critério A15, na API: com o consumidor pausado e o RabbitMQ fora, o Orders continua aceitando pedidos.</summary>
public sealed class PausedOrdersTests
{
    [Fact]
    public async Task Api_accepts_orders_while_the_broker_is_away()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));

        await using (await UnstableDatabase.StartAsync(infrastructure, "orders"))
        {
            await UnstableDatabase.SendManyAsync(() =>
                infrastructure.SendAsync(Topology.Inventory, Topology.StockEvents, new StockReserved(Guid.NewGuid())));
            await orders.WaitForOutputAsync("Paused listener");
            await infrastructure.Broker.StopAsync(TestContext.Current.CancellationToken);
            await orders.WaitForOutputAsync("Unable to open a Rabbit MQ channel");
        }

        // A primeira chamada ainda pode pegar uma conexão que o banco derrubou.
        await Eventually.TrueAsync(
            async () => (await orders.Client.PlaceOrderAsync("pedido-com-consumidor-pausado", ("CANETA-AZUL", 1))).StatusCode == HttpStatusCode.Accepted,
            () => "A API não voltou a aceitar pedidos.");
        Assert.False(orders.HasExited);
    }
}

/// <summary>Invariante C3: a falha do banco, sozinha, pausa o consumidor e não encerra o serviço.</summary>
public sealed class DatabaseOutageTests
{
    [Fact]
    public async Task Service_keeps_running_when_only_the_database_fails()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var gateway = await ServiceProcess.StartAsync("FakeGateway", infrastructure.RuntimeSettings("FakeGateway"));
        var settings = infrastructure.RuntimeSettings("Payments");
        settings["Gateway:Url"] = gateway.Client.BaseAddress!.ToString();
        await using var payments = await ServiceProcess.StartAsync("Payments", settings);

        await using (await UnstableDatabase.StartAsync(infrastructure, "payments"))
        {
            await UnstableDatabase.SendChargesAsync(infrastructure);
            await payments.WaitForOutputAsync("Paused listener");
        }

        await UnstableDatabase.WaitForChargesAsync(infrastructure);
        Assert.False(payments.HasExited);
    }
}

/// <summary>
/// O banco de um serviço que falha e volta: só uma conexão é aceita, e ela é derrubada a cada segundo. Fechado o tempo
/// todo, ele não reproduziria o defeito, que precisa de uma tentativa de retomar o consumidor.
/// </summary>
internal sealed partial class UnstableDatabase : IAsyncDisposable
{
    // Mais do que os consumidores esquecidos conseguem prender: 32 cada um.
    private const int Messages = 150;

    private readonly CancellationTokenSource _stop = new();
    private readonly NpgsqlConnection _admin;
    private readonly string _role;
    private readonly Task _loop;

    private UnstableDatabase(NpgsqlConnection admin, string role)
    {
        _admin = admin;
        _role = role;
        _loop = DropConnectionsAsync();
    }

    public static async Task<UnstableDatabase> StartAsync(InfrastructureFixture infrastructure, string service)
    {
        var admin = await infrastructure.ConnectToDatabaseAsync("postgres", "postgres");
        await LimitConnectionsAsync(admin, $"{service}_app", 1);

        return new UnstableDatabase(admin, $"{service}_app");
    }

    public static Task SendChargesAsync(InfrastructureFixture infrastructure) => SendManyAsync(
        () => infrastructure.SendAsync(Topology.Orders, Topology.PaymentCommands, new ChargePayment(Guid.NewGuid(), 10m)));

    public static Task SendManyAsync(Func<Task> send) =>
        Task.WhenAll(Enumerable.Range(0, Messages).Chunk(Messages / 10).Select(async chunk =>
        {
            foreach (var _ in chunk)
            {
                await send();
            }
        }));

    /// <summary>
    /// O limite cobre o minuto que o Wolverine leva para dar por morto o processo anterior e assumir as mensagens dele.
    /// </summary>
    public static async Task WaitForChargesAsync(InfrastructureFixture infrastructure)
    {
        var approved = 0L;
        await Eventually.TrueAsync(
            async () =>
            {
                approved = await infrastructure.ScalarAsync<long>("payments", $"SELECT count(*) FROM payments WHERE status = 'Approved'");
                return approved == Messages;
            },
            () => $"Só {approved} de {Messages} cobranças terminaram.",
            TimeSpan.FromMinutes(3));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        await LimitConnectionsAsync(_admin, _role, -1);
        await _admin.DisposeAsync();
        _stop.Dispose();
    }

    private async Task DropConnectionsAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            await using var command = new NpgsqlCommand("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE usename = $1", _admin);
            command.Parameters.Add(new() { Value = _role });
            await command.ExecuteNonQueryAsync();
            await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private static async Task LimitConnectionsAsync(NpgsqlConnection admin, string role, int limit)
    {
        Assert.Matches(RoleName(), role);
#pragma warning disable CA2100 // Um comando de administração não aceita parâmetros, e o nome acabou de ser conferido.
        await using var command = new NpgsqlCommand($"ALTER ROLE {role} CONNECTION LIMIT {limit}", admin);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex("^[a-z_]+$")]
    private static partial Regex RoleName();
}
