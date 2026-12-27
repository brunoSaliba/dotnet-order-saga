using System.Text.Json;
using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A9 (guardar e reprocessar) e invariante S3.</summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class DeadLetterTests(OrderFlowFixture flow)
{
    public static TheoryData<string> InvalidMessages => ["malformed", "unknown type", "no type", "negative quantity"];

    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public async Task Invalid_message_is_kept_as_dead_and_does_not_block_the_next_one(string kind)
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var reserveStock = typeof(ReserveStock).FullName;
        var invalidOrder = Guid.NewGuid();
        var valid = new ReserveStock(await flow.CreatePendingOrderAsync(), [new StockRequest(sku, 1)]);
        string BodyWith(int quantity) =>
            JsonSerializer.Serialize(new ReserveStock(invalidOrder, [new StockRequest(sku, quantity)]), JsonSerializerOptions.Web);

        var id = kind switch
        {
            "malformed" => await SendAsync(reserveStock, BodyWith(1)[..^3]),
            "unknown type" => await SendAsync("OrderSaga.Contracts.DropStock", BodyWith(1)),
            "no type" => await SendAsync(null, BodyWith(1)),
            _ => await SendAsync(reserveStock, BodyWith(-5)),
        };
        await flow.SendToInventoryAsync(valid);

        await flow.Orders.WaitForStatusAsync(valid.OrderId, "AwaitingPayment");
        await Eventually.TrueAsync(() => flow.IsDeadAsync("inventory", id), () => "A mensagem inválida não foi guardada como morta.");
        Assert.Equal(9, await flow.StockOfAsync(sku));
        Assert.Equal(0L, await flow.ScalarAsync<long>("inventory", $"SELECT count(*) FROM reservations WHERE order_id = {invalidOrder}"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"orderId\":\"6f1d1d0e-3f0c-4f0e-9d43-0d5f3a1c7b52\"}")]
    public async Task Answer_about_an_unknown_order_is_kept_as_dead(string body)
    {
        var id = await flow.SendAsync(Topology.Inventory, Topology.StockEvents, typeof(StockReserved).FullName, body);

        await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", id), () => "A resposta inválida não foi guardada como morta.");
    }

    [Fact]
    public async Task Release_without_an_order_is_kept_as_dead()
    {
        var id = await flow.SendAsync(Topology.Orders, Topology.StockCommands, new ReleaseStock(Guid.Empty));

        await Eventually.TrueAsync(() => flow.IsDeadAsync("inventory", id), () => "A devolução inválida não foi guardada como morta.");
    }

    [Fact]
    public async Task Message_that_keeps_failing_is_retried_and_then_kept_as_dead()
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var command = new ReserveStock(Guid.NewGuid(), [new StockRequest(sku, 1)]);
        await FailReservationOfAsync(command.OrderId);

        var id = await flow.SendToInventoryAsync(command);

        await Eventually.TrueAsync(() => flow.IsDeadAsync("inventory", id), () => "A mensagem não foi guardada como morta.");
        // A primeira tentativa e as três repetições. A sequência conta mesmo quando a transação é desfeita.
        Assert.Equal(4L, await flow.ScalarAsync<long>("inventory", $"SELECT last_value FROM test_attempts"));
        // A falha vem depois da baixa e da linha do pedido: as duas precisam ter sido desfeitas.
        Assert.Equal(10, await flow.StockOfAsync(sku));
        Assert.Equal(0L, await flow.ScalarAsync<long>("inventory", $"SELECT count(*) FROM reservations WHERE order_id = {command.OrderId}"));
    }

    [Fact]
    public async Task Replayed_message_moves_the_order_on_and_reserves_once()
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var command = new ReserveStock(await flow.CreatePendingOrderAsync(), [new StockRequest(sku, 3)]);
        await flow.ExecuteAsync(
            "inventory",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION replay_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'falha provocada pelo teste'; END $$;
                CREATE TRIGGER replay_fail BEFORE INSERT ON reservation_items
                  FOR EACH ROW WHEN (NEW.order_id = '{{command.OrderId}}') EXECUTE FUNCTION replay_fail();
                """),
            role: "owner");
        var id = await flow.SendToInventoryAsync(command);
        await Eventually.TrueAsync(() => flow.IsDeadAsync("inventory", id), () => "A mensagem não foi guardada como morta.");
        await flow.ExecuteAsync("inventory", $"DROP TRIGGER replay_fail ON reservation_items", role: "owner");

        await flow.ReplayAsync("Inventory", id);

        await flow.Orders.WaitForStatusAsync(command.OrderId, "AwaitingPayment", TimeSpan.FromMinutes(1));
        Assert.Equal(7, await flow.StockOfAsync(sku));
        Assert.False(await flow.IsDeadAsync("inventory", id));
    }

    private Task<Guid> SendAsync(string? messageType, string body) =>
        flow.SendAsync(Topology.Orders, Topology.StockCommands, messageType, body);

    // Um defeito que só atinge este pedido: o gatilho continua na tabela durante os outros testes.
    private Task FailReservationOfAsync(Guid orderId) => flow.ExecuteAsync(
        "inventory",
        System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
            CREATE SEQUENCE test_attempts;
            CREATE FUNCTION test_fail() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              PERFORM nextval('test_attempts');
              RAISE EXCEPTION 'falha provocada pelo teste';
            END $$;
            CREATE TRIGGER test_fail BEFORE INSERT ON reservation_items
              FOR EACH ROW WHEN (NEW.order_id = '{{orderId}}') EXECUTE FUNCTION test_fail();
            """),
        role: "owner");
}
