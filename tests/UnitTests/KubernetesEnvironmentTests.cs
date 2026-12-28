using OrderSaga.ChaosRunner;

namespace OrderSaga.UnitTests;

/// <summary>Invariantes C1 e C2 da FEAT-005: no cluster, o teste de caos só atinge este projeto e só lê os bancos.</summary>
public sealed class KubernetesEnvironmentTests
{
    // O comando roda dentro do nó, com a credencial que está lá, e não com o kubeconfig do usuário.
    private static readonly string[] ThisCluster =
        ["exec", "order-saga-control-plane", "kubectl", "--kubeconfig=/etc/kubernetes/admin.conf", "-n", "order-saga"];

    [Fact]
    public void Every_command_runs_inside_the_node_of_this_cluster() =>
        Assert.Equal([.. ThisCluster, "get", "pods"], KubernetesEnvironment.KubectlArguments("get", "pods"));

    [Fact]
    public void Every_script_runs_inside_the_node_of_this_cluster() => Assert.Equal(
        ["exec", "order-saga-control-plane", "timeout", "250", "bash", "-c", "um\ndois", "teste", "payments"],
        KubernetesEnvironment.ScriptArguments("um\r\ndois", "payments"));

    [Fact]
    public void Every_query_runs_in_a_read_only_session()
    {
        var arguments = KubernetesEnvironment.QueryArguments("orders", "SELECT 1");

        Assert.Equal(
            [.. ThisCluster, "exec", "postgres-0", "--", "env", "PGOPTIONS=-c default_transaction_read_only=on", "psql"], arguments[..12]);
        Assert.Equal("SELECT 1", arguments[^1]);
    }
}
