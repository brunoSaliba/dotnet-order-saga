using System.Net;
using System.Net.Http.Json;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A14 (aprovação e recusa por configuração) e a parte do gateway nas invariantes S7 e S8.</summary>
public sealed class FakeGatewayTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task Processed_key_keeps_its_result_after_the_mode_changes()
    {
        var (approved, declined, voided) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using (var approving = await StartAsync("Approve"))
        {
            Assert.Equal("approved", await ChargeAsync(approving, approved, 10m));
        }

        await using var declining = await StartAsync("Decline");
        Assert.Equal("approved", await ChargeAsync(declining, approved, 10m));
        Assert.Equal("declined", await ChargeAsync(declining, declined, 10m));
        Assert.Equal("declined", await ChargeAsync(declining, declined, 10m));
        // Anular vale para uma chave nunca usada, e nenhuma cobrança passa depois.
        Assert.Equal("voided", await VoidAsync(declining, voided));
        Assert.Equal("voided", await ChargeAsync(declining, voided, 10m));

        Assert.Equal((10m, 0m, 0m), (
            await infrastructure.HeldAmountAsync(approved),
            await infrastructure.HeldAmountAsync(declined),
            await infrastructure.HeldAmountAsync(voided)));
    }

    [Fact]
    public async Task Same_key_with_another_amount_is_refused()
    {
        var key = Guid.NewGuid();
        await using var gateway = await StartAsync("Approve");
        await ChargeAsync(gateway, key, 10m);

        using var response = await PostChargeAsync(gateway, key, 11m);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal((10m, 1L), (await infrastructure.HeldAmountAsync(key), await infrastructure.LedgerEntriesAsync(key)));
    }

    [Fact]
    public async Task First_charge_and_first_void_at_the_same_time_hold_no_money()
    {
        await using var gateway = await StartAsync("Approve");
        var keys = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToList();

        await Task.WhenAll(keys.SelectMany(key => new[] { ChargeAsync(gateway, key, 10m), VoidAsync(gateway, key) }));

        foreach (var key in keys)
        {
            Assert.Equal(0m, await infrastructure.HeldAmountAsync(key));
            Assert.Equal("voided", await ChargeAsync(gateway, key, 10m));
        }
    }

    private Task<ServiceProcess> StartAsync(string mode)
    {
        var settings = infrastructure.RuntimeSettings("FakeGateway");
        settings["Gateway:Mode"] = mode;

        return ServiceProcess.StartAsync("FakeGateway", settings);
    }

    private static Task<HttpResponseMessage> PostChargeAsync(ServiceProcess gateway, Guid key, decimal amount) =>
        gateway.Client.PostAsJsonAsync("/charges", new { key, amount }, TestContext.Current.CancellationToken);

    private static async Task<string> ChargeAsync(ServiceProcess gateway, Guid key, decimal amount) =>
        await ResultAsync(await PostChargeAsync(gateway, key, amount));

    private static async Task<string> VoidAsync(ServiceProcess gateway, Guid key) =>
        await ResultAsync(await gateway.Client.PostAsync($"/charges/{key}/void", content: null, TestContext.Current.CancellationToken));

    private static async Task<string> ResultAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.JsonAsync()).GetProperty("result").GetString()!;
        }
    }
}
