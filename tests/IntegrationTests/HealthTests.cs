using System.Net;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério B2.</summary>
public sealed class HealthTests(InfrastructureFixture infrastructure)
{
    public static TheoryData<string> Services => [.. InfrastructureFixture.Databases.Keys];

    [Theory]
    [MemberData(nameof(Services))]
    public async Task Service_is_live_and_ready(string service)
    {
        await using var process = await ServiceProcess.StartAsync(service, infrastructure.RuntimeSettings(service));

        Assert.Equal(HttpStatusCode.OK, (await process.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Service_stays_ready_when_the_broker_goes_down()
    {
        await using var broker = infrastructure.CreateBroker();
        await broker.StartAsync(TestContext.Current.CancellationToken);
        await ServiceProcess.RunCommandAsync("Orders", infrastructure.PrepareSettings("Orders", broker), "prepare");
        await using var process = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders", broker));

        await broker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, (await process.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
    }

    // Só o FakeGateway inicia sem banco: os outros dependem dele para iniciar o Wolverine.
    // A verificação é a mesma nos quatro, em ServiceDefaults.
    [Fact]
    public async Task Service_without_its_database_is_live_but_not_ready()
    {
        var settings = infrastructure.RuntimeSettings("FakeGateway");
        settings["Database:Port"] = "1";

        await using var process = await ServiceProcess.StartAsync("FakeGateway", settings);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await process.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
    }
}
