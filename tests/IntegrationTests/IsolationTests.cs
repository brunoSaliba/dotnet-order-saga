using Npgsql;
using OrderSaga.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace OrderSaga.IntegrationTests;

/// <summary>Invariante S4: um serviço só acessa o próprio banco e as próprias filas.</summary>
public sealed class IsolationTests(InfrastructureFixture infrastructure)
{
    [Theory]
    [InlineData("payments")]
    // Bancos que já vêm com o PostgreSQL.
    [InlineData("postgres")]
    [InlineData("template1")]
    public async Task Service_user_cannot_connect_to_another_database(string database)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => infrastructure.ConnectToDatabaseAsync(database, "inventory_app"));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Service_user_cannot_create_tables()
    {
        await using var connection = await infrastructure.ConnectToDatabaseAsync("orders", "orders_app");
        await using var command = new NpgsqlCommand("CREATE TABLE public.intruder (id int)", connection);

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Service_user_can_publish_to_its_own_exchange()
    {
        await PublishAsync("inventory", Topology.Inventory.Exchange, "nowhere");
    }

    [Theory]
    [InlineData("payments.events", "orders.events")]
    // A exchange padrão entrega direto em qualquer fila pelo nome.
    [InlineData("", "orders.events")]
    public async Task Service_user_cannot_publish_as_another_service(string exchange, string routingKey)
    {
        await AssertRefusedAsync(() => PublishAsync("inventory", exchange, routingKey));
    }

    [Fact]
    public async Task Service_user_cannot_read_another_queue()
    {
        await using var connection = await infrastructure.ConnectToBrokerAsync("inventory");
        await using var channel = await connection.CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken);

        await AssertRefusedAsync(() => channel.BasicGetAsync(Topology.Payments.Queue, autoAck: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Service_user_cannot_create_queues()
    {
        await using var connection = await infrastructure.ConnectToBrokerAsync("inventory");
        await using var channel = await connection.CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken);

        await AssertRefusedAsync(() => channel.QueueDeclareAsync("inventory.intruder", cancellationToken: TestContext.Current.CancellationToken));
    }

    private async Task PublishAsync(string user, string exchange, string routingKey)
    {
        await using var connection = await infrastructure.ConnectToBrokerAsync(user);
        // Com confirmação, a recusa do broker chega como exceção no próprio publish.
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            TestContext.Current.CancellationToken);

        await channel.BasicPublishAsync(exchange, routingKey, "{}"u8.ToArray(), TestContext.Current.CancellationToken);
    }

    private static async Task AssertRefusedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<OperationInterruptedException>(action);

        Assert.Equal((ushort)Constants.AccessRefused, error.ShutdownReason?.ReplyCode);
    }
}
