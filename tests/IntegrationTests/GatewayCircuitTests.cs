using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>
/// Critério A16 e invariantes S7 e S9: com o gateway falhando, o Payments para de chamá-lo. Cada teste tem o próprio
/// ambiente, porque o circuito vale para o serviço inteiro.
/// </summary>
public sealed class GatewayCircuitTests
{
    [Fact]
    public async Task Open_circuit_calls_nobody_and_decides_nothing()
    {
        // Uma pausa muito maior que o teste: numa máquina lenta, uma curta poderia acabar no meio dele.
        await using var flow = await StartAsync(pause: "00:05:00");
        var (charged, cancelled) = (Guid.NewGuid(), Guid.NewGuid());
        Guid[] failed = [Guid.NewGuid(), Guid.NewGuid()];
        // Lento demais, e não com erro: um timeout também precisa contar como falha. O outro teste usa o 503.
        flow.Gateway.When(GatewayProxy.Charge, Guid.Empty, async forward =>
        {
            await Task.Delay(TimeSpan.FromSeconds(7));
            return await forward();
        });
        await Task.WhenAll(failed.Select(async id => await flow.WaitUntilScheduledAsync(await flow.ChargeAsync(id, 10m))));
        flow.Gateway.Reset(GatewayProxy.Charge, Guid.Empty);

        // O gateway já responderia a estes, mas o circuito está aberto.
        await flow.WaitUntilScheduledAsync(await flow.ChargeAsync(charged, 10m));
        await flow.WaitUntilScheduledAsync(await flow.CancelAsync(cancelled));

        Assert.Equal((0, 0), (flow.Gateway.CallsOf(GatewayProxy.Charge, charged), flow.Gateway.CallsOf(GatewayProxy.Void, cancelled)));
        Assert.Equal(("Pending", "Cancelling"), (await flow.StatusOfAsync(charged), await flow.StatusOfAsync(cancelled)));
        Assert.All([.. failed, charged, cancelled], id => Assert.Equal(0, flow.AnswersOf(id)));
    }

    [Fact]
    public async Task Orders_are_charged_once_when_the_gateway_is_back()
    {
        await using var flow = await StartAsync(pause: "00:00:01");
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        // Cobra e responde erro, o pior caso.
        flow.Gateway.When(GatewayProxy.Charge, Guid.Empty, async forward =>
        {
            await forward();
            return new GatewayAnswer(503, "");
        });

        await Task.WhenAll(ids.Select(async id => await flow.WaitUntilScheduledAsync(await flow.ChargeAsync(id, 10m))));
        Assert.Contains("Circuito aberto", flow.PaymentsLog, StringComparison.Ordinal);
        flow.Gateway.Reset(GatewayProxy.Charge, Guid.Empty);

        foreach (var id in ids)
        {
            await flow.WaitForAnswersAsync<PaymentApproved>(id, limit: TimeSpan.FromMinutes(2));
            Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
            Assert.Equal(1, flow.AnswersOf(id));
        }

        Assert.Contains("Circuito fechado", flow.PaymentsLog, StringComparison.Ordinal);
    }

    private static async Task<PaymentFlowFixture> StartAsync(string pause)
    {
        var flow = new PaymentFlowFixture
        {
            CircuitSettings = new() { ["Gateway:CircuitPause"] = pause, ["Gateway:CircuitMinimumCalls"] = "2" },
        };
        await flow.InitializeAsync();

        return flow;
    }
}
