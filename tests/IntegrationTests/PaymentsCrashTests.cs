namespace OrderSaga.IntegrationTests;

/// <summary>Critério A6: o Payments cai depois de o gateway cobrar e antes de gravar o resultado.</summary>
public sealed class PaymentsCrashTests
{
    // O Wolverine leva pouco mais de um minuto para considerar morto o processo que caiu.
    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Crash_after_the_charge_does_not_charge_again()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var gateway = await ServiceProcess.StartAsync("FakeGateway", infrastructure.RuntimeSettings("FakeGateway"));
        await using var proxy = await GatewayProxy.StartAsync(gateway.Client.BaseAddress!);
        var settings = infrastructure.RuntimeSettings("Payments");
        settings["Gateway:Url"] = proxy.Url;
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        await using var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));
        var sku = await infrastructure.CreateProductAsync(stock: 10, price: 12.50m);
        var never = new TaskCompletionSource();
        proxy.When(GatewayProxy.Charge, Guid.Empty, async forward =>
        {
            var answer = await forward();
            await never.Task;
            return answer;
        });
        Guid id;

        await using (await ServiceProcess.StartAsync("Payments", settings))
        {
            id = await (await orders.Client.PlaceOrderAsync("pedido-com-queda", (sku, 2))).IdAsync();
            await Eventually.TrueAsync(async () => await infrastructure.HeldAmountAsync(id) == 25m, () => "O gateway não cobrou.");
            // O fim do bloco mata o processo, que ainda espera a resposta.
        }

        Assert.Equal("Pending", await infrastructure.ScalarAsync<string>("payments", $"SELECT status FROM payments WHERE order_id = {id}"));
        proxy.Reset(GatewayProxy.Charge, Guid.Empty);
        await using var restarted = await ServiceProcess.StartAsync("Payments", settings);

        await orders.Client.WaitForStatusAsync(id, "Confirmed", RecoveryLimit);
        // Pelo menos duas: outra tentativa é permitida, desde que não cobre de novo.
        Assert.True(proxy.CallsOf(GatewayProxy.Charge, id) >= 2);
        Assert.Equal((25m, 1L), (await infrastructure.HeldAmountAsync(id), await infrastructure.LedgerEntriesAsync(id)));
        Assert.Equal(8, await infrastructure.StockOfAsync(sku));
        never.SetCanceled(TestContext.Current.CancellationToken);
    }
}
