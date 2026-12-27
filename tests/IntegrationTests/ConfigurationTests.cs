namespace OrderSaga.IntegrationTests;

/// <summary>Uma configuração inválida impede o serviço de iniciar, em vez de aparecer só no primeiro pedido.</summary>
public sealed class ConfigurationTests(InfrastructureFixture infrastructure)
{
    [Theory]
    [InlineData("Orders", "Orders:Deadline", "00:00:00.5")]
    [InlineData("FakeGateway", "Gateway:Mode", "Maybe")]
    [InlineData("FakeGateway", "Gateway:Mode", "7")]
    [InlineData("FakeGateway", "Gateway:Latency", "5")] // Seriam 5 dias.
    [InlineData("FakeGateway", "Gateway:ErrorRate", "1.5")]
    [InlineData("Payments", "Gateway:Url", "ftp://gateway")]
    [InlineData("Payments", "Gateway:CircuitPause", "00:00:00")]
    [InlineData("Payments", "Gateway:CircuitMinimumCalls", "1")]
    public async Task Service_does_not_start_with_an_invalid_value(string service, string key, string value)
    {
        var settings = infrastructure.RuntimeSettings(service);
        settings[key] = value;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceProcess.StartAsync(service, settings));

        Assert.Contains(key, failure.Message, StringComparison.Ordinal);
    }
}
