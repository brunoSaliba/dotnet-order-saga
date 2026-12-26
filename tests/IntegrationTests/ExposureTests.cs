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
    public void Compose_publishes_only_the_api_and_grafana_and_only_on_loopback()
    {
        var published = ComposeFile.Services
            .Where(service => service.Value.TryGetProperty("ports", out _))
            .SelectMany(service => service.Value.GetProperty("ports").EnumerateArray()
                .Select(port => $"{service.Name}:{port.GetProperty("target")} em {port.GetProperty("host_ip")}"));

        Assert.Equal(["grafana:3000 em 127.0.0.1", "orders:8080 em 127.0.0.1"], published.Order());
        Assert.DoesNotContain(ComposeFile.Services, service => service.Value.TryGetProperty("network_mode", out _));
    }

    [Fact]
    public void Only_payments_and_the_database_share_a_network_with_the_gateway()
    {
        var gatewayNetworks = NetworksOf(Service("fake-gateway")).ToList();
        var neighbours = ComposeFile.Services
            .Where(service => NetworksOf(service.Value).Intersect(gatewayNetworks).Any())
            .Select(service => service.Name);

        Assert.Equal(["fake-gateway", "payments", "postgres", "prepare-fake-gateway"], neighbours.Order());
    }

    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("inventory", "inventory")]
    [InlineData("payments", "payments")]
    [InlineData("fake-gateway", "gateway")]
    public void Running_service_receives_only_its_own_restricted_credentials(string service, string database)
    {
        string[] expected = service == "fake-gateway"
            ? [$"{database}_app_password"]
            : [$"{database}_app_password", $"rabbitmq_{service}_password"];

        var secrets = Service(service).GetProperty("secrets").EnumerateArray()
            .Select(secret => secret.GetProperty("source").GetString()!);

        Assert.Equal(expected, secrets.Order());
        Assert.Equal($"{database}_app", Service(service).GetProperty("environment").GetProperty("Database__Username").GetString());
    }

    private static JsonElement Service(string name) => ComposeFile.Services.Single(service => service.Name == name).Value;

    private static IEnumerable<string> NetworksOf(JsonElement service) =>
        service.TryGetProperty("networks", out var networks)
            ? networks.EnumerateObject().Select(network => network.Name)
            : [];
}
