using OrderSaga.ServiceDefaults;

namespace OrderSaga.IntegrationTests;

/// <summary>Critério A14: em funcionamento, os quatro serviços juntos cabem no limite de conexões do PostgreSQL.</summary>
public sealed class ConnectionBudgetTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task Every_service_fits_in_the_connection_limit()
    {
        // O pool do Entity Framework, o do Wolverine e a conexão em que ele elege o líder. O gateway só tem o primeiro.
        const int messagingService = 2 * DatabaseExtensions.MaxConnectionsPerPool + 1;
        const int needed = 3 * messagingService + DatabaseExtensions.MaxConnectionsPerPool;

        var available = await infrastructure.ScalarAsync<int>("orders", $"""
            SELECT current_setting('max_connections')::int - current_setting('superuser_reserved_connections')::int
              - current_setting('reserved_connections')::int
            """);

        Assert.InRange(needed, 1, available);
    }
}
