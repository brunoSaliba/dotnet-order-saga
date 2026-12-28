using System.Globalization;
using System.Text.RegularExpressions;
using OrderSaga.ServiceDefaults;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A14: em funcionamento, os quatro serviços juntos cabem no limite de conexões do PostgreSQL.</summary>
public sealed partial class ConnectionBudgetTests(InfrastructureFixture infrastructure)
{
    // O pool do Entity Framework, o do Wolverine e a conexão em que ele elege o líder. O gateway só tem o primeiro.
    private const int MessagingService = 2 * DatabaseExtensions.MaxConnectionsPerPool + 1;
    private const int AllServices = 3 * MessagingService + DatabaseExtensions.MaxConnectionsPerPool;

    [Fact]
    public async Task Every_service_fits_in_the_connection_limit()
    {
        var limit = await infrastructure.ScalarAsync<int>("orders", $"SELECT current_setting('max_connections')::int");

        Assert.InRange(AllServices, 1, limit - await ReservedAsync());
    }

    /// <summary>No cluster, a atualização de todos ao mesmo tempo deixa dois processos de cada serviço no ar.</summary>
    [Fact]
    public async Task Every_service_twice_fits_in_the_connection_limit_of_the_cluster()
    {
        var manifest = await File.ReadAllTextAsync(
            Repository.PathTo("deploy", "kubernetes", "postgres.yaml"), TestContext.Current.CancellationToken);
        var limit = int.Parse(MaxConnections().Match(manifest).Groups[1].Value, CultureInfo.InvariantCulture);

        Assert.InRange(2 * AllServices, 1, limit - await ReservedAsync());
    }

    /// <summary>As vagas que o PostgreSQL guarda para administradores.</summary>
    private Task<int> ReservedAsync() => infrastructure.ScalarAsync<int>(
        "orders", $"SELECT current_setting('superuser_reserved_connections')::int + current_setting('reserved_connections')::int");

    [GeneratedRegex(@"max_connections=(\d+)")]
    private static partial Regex MaxConnections();
}
