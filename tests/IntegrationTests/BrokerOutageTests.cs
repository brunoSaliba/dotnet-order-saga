using System.Net;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A1 com o Orders em execução o tempo todo.</summary>
public sealed class BrokerOutageTests
{
    [Fact]
    public async Task Order_accepted_without_the_broker_continues_when_it_returns()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        await using var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));

        await infrastructure.Broker.StopAsync(TestContext.Current.CancellationToken);
        var response = await orders.Client.PlaceOrderAsync("pedido-sem-broker", ("CANETA-AZUL", 1));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await infrastructure.Broker.StartAsync(TestContext.Current.CancellationToken);

        await orders.Client.WaitForStatusAsync(await response.IdAsync(), "AwaitingPayment", TimeSpan.FromMinutes(1));
    }
}

/// <summary>Critério A1 quando o Orders também cai, com a mensagem ainda no outbox.</summary>
public sealed class OrdersCrashTests
{
    // O Wolverine leva pouco mais de um minuto para considerar morto o processo que caiu.
    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Order_accepted_without_the_broker_survives_a_crash()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        Guid id;

        await using (var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders")))
        {
            await infrastructure.Broker.StopAsync(TestContext.Current.CancellationToken);
            var response = await orders.Client.PlaceOrderAsync("pedido-sem-broker", ("CANETA-AZUL", 1));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            id = await response.IdAsync();
            // O fim do bloco mata o processo, sem chance de ele terminar o que estava fazendo.
        }

        await infrastructure.Broker.StartAsync(TestContext.Current.CancellationToken);
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        await using var restarted = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));

        await restarted.Client.WaitForStatusAsync(id, "AwaitingPayment", RecoveryLimit);
    }
}

/// <summary>Critério A1 quando o broker demora mais que o prazo do pedido para voltar.</summary>
public sealed class LongBrokerOutageTests
{
    [Fact]
    public async Task Order_past_the_deadline_during_the_outage_is_cancelled_when_the_broker_returns()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        var sku = await infrastructure.CreateProductAsync(stock: 10);
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        var (gateway, payments) = await ShortDeadlineFixture.StartPaymentsAsync(infrastructure, "Approve");
        await using var stopGateway = gateway;
        await using var stopPayments = payments;
        var settings = infrastructure.RuntimeSettings("Orders");
        settings["Orders:Deadline"] = "00:00:05";
        await using var orders = await ServiceProcess.StartAsync("Orders", settings);

        await infrastructure.Broker.StopAsync(TestContext.Current.CancellationToken);
        var id = await (await orders.Client.PlaceOrderAsync("pedido-sem-broker", (sku, 3))).IdAsync();
        await orders.Client.WaitForStatusAsync(id, "Cancelling");
        await infrastructure.Broker.StartAsync(TestContext.Current.CancellationToken);

        await orders.Client.WaitForStatusAsync(id, "Cancelled", TimeSpan.FromMinutes(2));
        // A reserva que esperava no outbox também chega, antes ou depois da devolução.
        await Eventually.TrueAsync(
            async () => await infrastructure.HandledAsync("inventory", id) >= 2, () => "O Inventory não recebeu a reserva e a devolução.");
        Assert.Equal(10, await infrastructure.StockOfAsync(sku));
        Assert.Equal(0L, await infrastructure.LedgerEntriesAsync(id));
    }
}
