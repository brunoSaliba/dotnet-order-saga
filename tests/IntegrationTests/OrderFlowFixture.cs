using System.Text;
using System.Text.Json;
using Npgsql;
using OrderSaga.Contracts;
using RabbitMQ.Client;

namespace OrderSaga.IntegrationTests;

[CollectionDefinition(nameof(OrderFlowFixture))]
public sealed class OrderFlowCollection : ICollectionFixture<OrderFlowFixture>;

/// <summary>
/// Orders e Inventory em execução, num PostgreSQL e num RabbitMQ só deles. Os outros testes ligam e matam
/// serviços, e um processo a mais no mesmo ambiente consumiria mensagens destes testes.
/// </summary>
public sealed class OrderFlowFixture : IAsyncLifetime
{
    private readonly InfrastructureFixture _infrastructure = new();
    private ServiceProcess? _orders;
    private ServiceProcess? _inventory;

    public HttpClient Orders => _orders!.Client;

    public string OrdersLog => _orders!.Output;

    public Task<string> DatabaseLogAsync() => _infrastructure.DatabaseLogAsync();

    public async ValueTask InitializeAsync()
    {
        await _infrastructure.InitializeAsync();
        var starting = new[] { "Orders", "Inventory" }
            .Select(service => ServiceProcess.StartAsync(service, _infrastructure.RuntimeSettings(service)));
        (_orders, _inventory) = await Task.WhenAll(starting) is [var orders, var inventory] ? (orders, inventory) : default;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in new[] { _orders, _inventory }.OfType<ServiceProcess>())
        {
            await process.DisposeAsync();
        }

        await _infrastructure.DisposeAsync();
    }

    /// <summary>Um produto só deste teste, com preço e saldo próprios.</summary>
    public async Task<string> CreateProductAsync(int stock, decimal price = 10m)
    {
        var sku = $"TESTE-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        await ExecuteAsync("orders", $"INSERT INTO products (sku, name, price) VALUES ({sku}, 'Produto de teste', {price})");
        await ExecuteAsync("inventory", $"INSERT INTO stock_items (sku, available) VALUES ({sku}, {stock})");

        return sku;
    }

    /// <summary>Um pedido já gravado no Orders, mas cujo comando ainda não foi enviado ao Inventory.</summary>
    public async Task<Guid> CreatePendingOrderAsync()
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("orders", $"INSERT INTO orders (id, status, total, created_at) VALUES ({id}, 'Pending', 10, now())");
        await ExecuteAsync("orders", $"INSERT INTO order_sagas (id, status, version) VALUES ({id}, 'Pending', 0)");

        return id;
    }

    public Task<int> StockOfAsync(string sku) =>
        ScalarAsync<int>("inventory", $"SELECT available FROM stock_items WHERE sku = {sku}");

    /// <summary>
    /// Quantas mensagens de um tipo, sobre um pedido, o serviço já recebeu. O inbox guarda cada uma por alguns
    /// minutos depois de processada.
    /// </summary>
    public Task<long> ReceivedAsync<TMessage>(string database, Guid orderId) =>
        ScalarAsync<long>(database, $"""
            SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
            WHERE message_type = {typeof(TMessage).FullName!} AND position(convert_to({orderId.ToString()}, 'UTF8') IN body) > 0
            """);

    public Task<bool> IsDeadAsync(string database, Guid messageId) =>
        ScalarAsync<bool>(database, $"SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_dead_letters WHERE id = {messageId})");

    public async Task<T> ScalarAsync<T>(string database, FormattableString sql, string role = "app")
    {
        await using var connection = await _infrastructure.ConnectToDatabaseAsync(database, $"{database}_{role}");
        await using var command = CommandFor(connection, sql);

        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    public async Task ExecuteAsync(string database, FormattableString sql, string role = "app")
    {
        await using var connection = await _infrastructure.ConnectToDatabaseAsync(database, $"{database}_{role}");
        await using var command = CommandFor(connection, sql);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Publica no lugar do Orders, com um id de mensagem novo a cada chamada.</summary>
    public Task<Guid> SendToInventoryAsync(ReserveStock command) =>
        SendAsync(Topology.Orders, Topology.Inventory, typeof(ReserveStock).FullName, JsonSerializer.Serialize(command, JsonSerializerOptions.Web));

    /// <summary>Publica um conteúdo qualquer com a credencial de um serviço.</summary>
    public async Task<Guid> SendAsync(ServiceTopology from, ServiceTopology to, string? messageType, string body)
    {
        var id = Guid.NewGuid();
        await using var connection = await _infrastructure.ConnectToBrokerAsync(from.Name);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            TestContext.Current.CancellationToken);
        await channel.BasicPublishAsync(
            from.Exchange,
            to.Queue,
            mandatory: true,
            new BasicProperties { MessageId = id.ToString(), Type = messageType, ContentType = "application/json", Persistent = true },
            Encoding.UTF8.GetBytes(body),
            TestContext.Current.CancellationToken);

        return id;
    }

    private static NpgsqlCommand CommandFor(NpgsqlConnection connection, FormattableString sql)
    {
        var names = Enumerable.Range(0, sql.ArgumentCount).Select(index => (object)$"@p{index}").ToArray();
#pragma warning disable CA2100 // O texto vem dos próprios testes, e cada valor vira um parâmetro.
        var command = new NpgsqlCommand(string.Format(null, sql.Format, names), connection);
#pragma warning restore CA2100
        for (var index = 0; index < sql.ArgumentCount; index++)
        {
            command.Parameters.AddWithValue($"p{index}", sql.GetArgument(index)!);
        }

        return command;
    }
}
