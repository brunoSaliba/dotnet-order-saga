using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Critérios A3 (reserva), A4 e A5 (sem saldo).</summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class StockReservationTests(OrderFlowFixture flow)
{
    [Theory]
    [InlineData(10, 8, "AwaitingPayment")]
    [InlineData(1, 1, "Cancelled")]
    public async Task Repeated_command_reserves_once_and_repeated_answers_change_nothing(int stock, int remaining, string status)
    {
        const int copies = 8;
        var sku = await flow.CreateProductAsync(stock);
        var command = new ReserveStock(await flow.CreatePendingOrderAsync(), [new StockRequest(sku, 2)]);

        // Cópias simultâneas e, depois da resposta, mais uma. Cada uma com um id de mensagem diferente.
        await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => flow.SendToInventoryAsync(command)));
        await WaitForAnswersAsync(command.OrderId, copies);
        await flow.SendToInventoryAsync(command);
        await WaitForAnswersAsync(command.OrderId, copies + 1);

        Assert.Equal(remaining, await flow.StockOfAsync(sku));
        var order = await flow.Orders.WaitForStatusAsync(command.OrderId, status);
        Assert.Equal(status, Assert.Single(order.GetProperty("timeline").EnumerateArray()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Simultaneous_orders_for_the_last_item_reserve_it_once()
    {
        const int buyers = 8;
        var sku = await flow.CreateProductAsync(stock: 1);

        var responses = await Task.WhenAll(Enumerable.Range(0, buyers).Select(_ => flow.Orders.PlaceOrderAsync(NewKey(), (sku, 1))));
        foreach (var response in responses)
        {
            var id = await response.IdAsync();
            await Eventually.TrueAsync(
                async () => await flow.ScalarAsync<string>("orders", $"SELECT status FROM orders WHERE id = {id}") != "Pending",
                () => $"O pedido {id} ficou sem resposta do estoque.");
        }

        Assert.Equal(0, await flow.StockOfAsync(sku));
        Assert.Equal(1L, await CountOrdersAsync(sku, "AwaitingPayment"));
        Assert.Equal(buyers - 1L, await CountOrdersAsync(sku, "Cancelled"));
    }

    [Fact]
    public async Task Order_without_stock_is_cancelled_and_reserves_nothing()
    {
        var available = await flow.CreateProductAsync(stock: 5);
        var missing = await flow.CreateProductAsync(stock: 1);

        var id = await (await flow.Orders.PlaceOrderAsync(NewKey(), (available, 2), (missing, 2))).IdAsync();
        await flow.Orders.WaitForStatusAsync(id, "Cancelled");

        Assert.Equal((5, 1), (await flow.StockOfAsync(available), await flow.StockOfAsync(missing)));
        Assert.Equal(0L, await flow.ScalarAsync<long>("inventory", $"SELECT count(*) FROM reservation_items WHERE order_id = {id}"));
        Assert.Equal(0L, await flow.ScalarAsync<long>("orders", $"SELECT count(*) FROM order_sagas WHERE id = {id}"));
    }

    // Conta só as já processadas: uma que falhasse iria para as mortas, e o total não fecharia.
    private Task WaitForAnswersAsync(Guid orderId, long expected) =>
        Eventually.TrueAsync(
            async () => await flow.ScalarAsync<long>("orders", $"""
                SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
                WHERE status = 'Handled' AND position(convert_to({orderId.ToString()}, 'UTF8') IN body) > 0
                """) == expected,
            () => $"O Orders não processou {expected} respostas do pedido {orderId}.");

    private Task<long> CountOrdersAsync(string sku, string status) =>
        flow.ScalarAsync<long>("orders", $"SELECT count(*) FROM orders JOIN order_items ON order_id = orders.id WHERE sku = {sku} AND status = {status}");

    private static string NewKey() => $"teste-{Guid.NewGuid():N}";
}
