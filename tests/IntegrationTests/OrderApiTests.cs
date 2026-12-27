using System.Net;
using Npgsql;
using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Critérios A2 e A8, invariantes S1 e S2.</summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class OrderApiTests(OrderFlowFixture flow)
{
    [Fact]
    public async Task Same_key_and_content_returns_the_same_order()
    {
        var key = NewKey();
        var (first, second) = (await flow.CreateProductAsync(stock: 10), await flow.CreateProductAsync(stock: 10));

        var original = await flow.Orders.PlaceOrderAsync(key, (first, 1), (second, 2));
        var repeated = await flow.Orders.PlaceOrderAsync(key, (second, 2), (first, 1));

        Assert.Equal(HttpStatusCode.Accepted, original.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(await original.IdAsync(), await repeated.IdAsync());
        Assert.EndsWith($"/orders/{await original.IdAsync()}", original.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Simultaneous_calls_with_the_same_key_create_one_order_and_send_one_command()
    {
        var key = NewKey();
        var sku = await flow.CreateProductAsync(stock: 10);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => flow.Orders.PlaceOrderAsync(key, (sku, 1))));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var id = Assert.Single((await Task.WhenAll(responses.Select(response => response.IdAsync()))).Distinct());
        await flow.Orders.WaitForStatusAsync(id, "AwaitingPayment");
        Assert.Equal(1L, await flow.ScalarAsync<long>("orders", $"SELECT count(DISTINCT order_id) FROM order_items WHERE sku = {sku}"));
        Assert.Equal(1L, await flow.ScalarAsync<long>("orders", $"SELECT count(*) FROM order_sagas WHERE id = {id}"));
        Assert.Equal(1L, await flow.ReceivedAsync<ReserveStock>("inventory", id));
        // Quem perde a corrida recebe um erro de chave duplicada, que também não pode expor a chave.
        Assert.DoesNotContain(key, flow.OrdersLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplicate_key_error_does_not_log_the_key()
    {
        var key = NewKey();
        var id = await flow.CreatePendingOrderAsync();
        await flow.ExecuteAsync("orders", $"INSERT INTO idempotency_keys (key, request_hash, order_id) VALUES ({key}, '', {id})");
        await Assert.ThrowsAsync<PostgresException>(() =>
            flow.ExecuteAsync("orders", $"INSERT INTO idempotency_keys (key, request_hash, order_id) VALUES ({key}, '', {id})"));

        // O PostgreSQL registra o erro. Sem conferir isso, a ausência da chave não provaria nada.
        Assert.Contains("pk_idempotency_keys", await flow.DatabaseLogAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(key, await flow.DatabaseLogAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("chave com espaco")]
    public async Task Missing_or_invalid_key_is_refused(string? key)
    {
        var sku = await flow.CreateProductAsync(stock: 10);

        var response = await flow.Orders.PlaceOrderAsync(key, (sku, 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Same_key_with_other_content_is_refused_and_creates_nothing()
    {
        var key = NewKey();
        var sku = await flow.CreateProductAsync(stock: 10);
        await flow.Orders.PlaceOrderAsync(key, (sku, 1));

        var response = await flow.Orders.PlaceOrderAsync(key, (sku, 2));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.False((await response.JsonAsync()).TryGetProperty("id", out _));
        Assert.Equal(1L, await flow.ScalarAsync<long>("orders", $"SELECT count(*) FROM order_items WHERE sku = {sku}"));
    }

    [Fact]
    public async Task Total_comes_from_the_catalog_and_a_price_in_the_body_is_refused()
    {
        var sku = await flow.CreateProductAsync(stock: 10, price: 12.34m);

        var withPrice = await flow.Orders.PlaceOrderAsync(NewKey(), new { items = new[] { new { sku, quantity = 1, price = 0.01m } } });
        var withStatus = await flow.Orders.PlaceOrderAsync(NewKey(), new { status = "Confirmed", items = new[] { new { sku, quantity = 1 } } });
        var accepted = await flow.Orders.PlaceOrderAsync(NewKey(), (sku, 3));

        Assert.Equal(HttpStatusCode.BadRequest, withPrice.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withStatus.StatusCode);
        Assert.Equal(37.02m, (await accepted.JsonAsync()).GetProperty("total").GetDecimal());
    }

    [Fact]
    public async Task Request_outside_the_limits_is_refused()
    {
        var sku = await flow.CreateProductAsync(stock: 1000);

        async Task AssertStatusAsync(HttpStatusCode expected, params (string, int)[] items) =>
            Assert.Equal(expected, (await flow.Orders.PlaceOrderAsync(NewKey(), items)).StatusCode);

        await AssertStatusAsync(HttpStatusCode.BadRequest);
        await AssertStatusAsync(HttpStatusCode.BadRequest, (sku, 0));
        await AssertStatusAsync(HttpStatusCode.BadRequest, (sku, 101));
        await AssertStatusAsync(HttpStatusCode.BadRequest, (sku, 1), (sku, 1));
        await AssertStatusAsync(HttpStatusCode.BadRequest, ("FORA-DO-CATALOGO", 1));
        await AssertStatusAsync(HttpStatusCode.BadRequest, [.. Enumerable.Range(0, 21).Select(index => ($"SKU-{index}", 1))]);
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, (new string('A', 20_000), 1));
    }

    [Fact]
    public async Task Order_shows_status_items_total_and_timeline()
    {
        var sku = await flow.CreateProductAsync(stock: 10, price: 5m);
        var id = await (await flow.Orders.PlaceOrderAsync(NewKey(), (sku, 2))).IdAsync();

        var order = await flow.Orders.WaitForStatusAsync(id, "AwaitingPayment");

        var item = Assert.Single(order.GetProperty("items").EnumerateArray());
        Assert.Equal((sku, 2, 5m), (item.GetProperty("sku").GetString(), item.GetProperty("quantity").GetInt32(), item.GetProperty("unitPrice").GetDecimal()));
        Assert.Equal(10m, order.GetProperty("total").GetDecimal());
        Assert.Equal(["Pending", "AwaitingPayment"], order.GetProperty("timeline").EnumerateArray().Select(entry => entry.GetProperty("status").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await flow.Orders.GetAsync($"/orders/{Guid.NewGuid()}", TestContext.Current.CancellationToken)).StatusCode);
    }

    private static string NewKey() => $"teste-{Guid.NewGuid():N}";
}
