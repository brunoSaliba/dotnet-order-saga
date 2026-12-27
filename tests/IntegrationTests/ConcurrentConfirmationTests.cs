using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Duas respostas ao mesmo tempo sobre a mesma saga: uma perde o conflito de versão e tenta de novo.</summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class ConcurrentConfirmationTests(OrderFlowFixture flow)
{
    [Fact]
    public async Task Simultaneous_confirmations_cancel_the_order()
    {
        var id = await flow.CreatePendingOrderAsync();
        await flow.ExecuteAsync("orders", $"UPDATE orders SET status = 'Cancelling' WHERE id = {id}");
        await flow.ExecuteAsync(
            "orders",
            $"UPDATE order_sagas SET status = 'Cancelling', stock_release_pending = true, payment_cancellation_pending = true WHERE id = {id}");
        // Quem grava primeiro demora, e a outra resposta tem tempo de ler a versão antiga.
        await flow.ExecuteAsync(
            "orders",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION slow_saga() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(1); RETURN NEW; END $$;
                CREATE TRIGGER slow_saga BEFORE UPDATE ON order_sagas
                  FOR EACH ROW WHEN (NEW.id = '{{id}}') EXECUTE FUNCTION slow_saga();
                """),
            role: "owner");

        var earlierLog = flow.OrdersLog.Length;

        await Task.WhenAll(
            flow.SendAsync(Topology.Inventory, Topology.StockEvents, new StockReleased(id)),
            flow.SendAsync(Topology.Payments, Topology.PaymentEvents, new PaymentCancelled(id)));

        await flow.Orders.WaitForStatusAsync(id, "Cancelled");
        // Sem o conflito, o teste não provaria nada.
        Assert.Contains("Concurrency", flow.OrdersLog[earlierLog..], StringComparison.Ordinal);
        Assert.Equal(0L, await flow.ScalarAsync<long>("orders", $"SELECT count(*) FROM order_sagas WHERE id = {id}"));
    }
}
