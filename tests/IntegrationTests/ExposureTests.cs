using System.Text.Json;
using Npgsql;

namespace OrderSaga.IntegrationTests;

/// <summary>Invariantes S5 (segredos) e S6 (rede).</summary>
public sealed class ExposureTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task Database_failure_does_not_log_the_password()
    {
        const string password = "senha-errada-que-nao-pode-vazar";
        var settings = infrastructure.RuntimeSettings("Orders");
        settings["Database:Password"] = password;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceProcess.StartAsync("Orders", settings));

        // Garante que a falha foi registrada; sem isso, a ausência da senha não provaria nada.
        Assert.Contains(PostgresErrorCodes.InvalidPassword, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(password, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_publishes_ports_only_on_loopback()
    {
        var ports = ComposeFile.Services
            .Where(service => service.Value.TryGetProperty("ports", out _))
            .SelectMany(service => service.Value.GetProperty("ports").EnumerateArray())
            .ToList();

        Assert.NotEmpty(ports);
        Assert.All(ports, port => Assert.Equal("127.0.0.1", port.GetProperty("host_ip").GetString()));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("fake-gateway")]
    [InlineData("inventory")]
    [InlineData("payments")]
    public void Compose_does_not_publish_internal_services(string service)
    {
        Assert.False(Service(service).TryGetProperty("ports", out _));
    }

    [Fact]
    public void Compose_does_not_publish_the_amqp_port()
    {
        var published = Service("rabbitmq").TryGetProperty("ports", out var ports)
            ? ports.EnumerateArray().Select(port => port.GetProperty("target").GetInt32())
            : [];

        Assert.DoesNotContain(5672, published);
    }

    [Fact]
    public void Only_payments_can_reach_the_gateway()
    {
        var gatewayNetworks = NetworksOf(Service("fake-gateway")).ToList();
        var reachable = new[] { "orders", "inventory", "payments" }
            .Where(name => NetworksOf(Service(name)).Intersect(gatewayNetworks).Any());

        Assert.Equal(["payments"], reachable);
    }

    private static JsonElement Service(string name) => ComposeFile.Services.Single(service => service.Name == name).Value;

    private static IEnumerable<string> NetworksOf(JsonElement service) =>
        service.TryGetProperty("networks", out var networks)
            ? networks.EnumerateObject().Select(network => network.Name)
            : [];
}
