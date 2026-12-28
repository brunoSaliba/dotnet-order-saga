using OrderSaga.ChaosRunner;

namespace OrderSaga.UnitTests;

/// <summary>Invariantes C1 e C2 da FEAT-004: o teste de caos só atinge este projeto e só lê os bancos.</summary>
public sealed class ComposeEnvironmentTests
{
    private static readonly string Root = Path.Combine("pasta", "do-repositorio");
    private static readonly string[] ThisProject = ["compose", "-p", "order-saga", "-f", Path.Combine(Root, "docker-compose.yml")];

    [Fact]
    public void Every_command_names_this_project_and_file() =>
        Assert.Equal([.. ThisProject, "kill", "payments"], ComposeEnvironment.ComposeArguments(Root, "kill", "payments"));

    [Fact]
    public void Every_query_runs_in_a_read_only_session()
    {
        var arguments = ComposeEnvironment.QueryArguments(Root, "orders", "SELECT 1");

        Assert.Equal([.. ThisProject, "exec", "-T", "-e", "PGOPTIONS=-c default_transaction_read_only=on", "postgres", "psql"], arguments[..11]);
        Assert.Equal("SELECT 1", arguments[^1]);
    }
}
