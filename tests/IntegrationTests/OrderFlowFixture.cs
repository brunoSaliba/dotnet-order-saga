namespace OrderSaga.IntegrationTests;

[CollectionDefinition(nameof(OrderFlowFixture))]
public sealed class OrderFlowCollection : ICollectionFixture<OrderFlowFixture>;

/// <summary>
/// Orders e Inventory em execução, num PostgreSQL e num RabbitMQ só deles. Os outros testes ligam e matam
/// serviços, e um processo a mais no mesmo ambiente consumiria mensagens destes testes. Sem o Payments, um pedido
/// com estoque fica parado em <c>AwaitingPayment</c>.
/// </summary>
public sealed class OrderFlowFixture : InfrastructureFixture
{
    private ServiceProcess? _orders;
    private ServiceProcess? _inventory;

    public HttpClient Orders => _orders!.Client;

    public string OrdersLog => _orders!.Output;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var starting = new[] { "Orders", "Inventory" }
            .Select(service => ServiceProcess.StartAsync(service, RuntimeSettings(service)));
        (_orders, _inventory) = await Task.WhenAll(starting) is [var orders, var inventory] ? (orders, inventory) : default;
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var process in new[] { _orders, _inventory }.OfType<ServiceProcess>())
        {
            await process.DisposeAsync();
        }

        await base.DisposeAsync();
    }
}
