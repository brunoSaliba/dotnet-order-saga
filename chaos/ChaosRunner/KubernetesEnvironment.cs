using System.Globalization;

namespace OrderSaga.ChaosRunner;

/// <summary>Como o processo antigo saiu numa atualização.</summary>
/// <param name="ExitCode">Zero se ele se encerrou sozinho, e 137 se o cluster o matou.</param>
/// <param name="Duration">Do pedido de encerramento até ele sair.</param>
public sealed record Shutdown(int ExitCode, TimeSpan Duration);

/// <summary>
/// O cluster local deste repositório. Todo comando roda dentro do nó dele, um contêiner de nome fixo: o kubeconfig do
/// usuário, que pode apontar para outro cluster, nunca é lido.
/// </summary>
public sealed class KubernetesEnvironment : IEnvironment
{
    private const string Node = "order-saga-control-plane";
    private const string Namespace = "order-saga";
    private const string Broker = "rabbitmq";

    /// <summary>Dentro do nó.</summary>
    private const string Credential = "/etc/kubernetes/admin.conf";

    /// <summary>O começo de todo script: um erro interrompe, e <c>k</c> é o kubectl deste cluster e deste projeto.</summary>
    private const string Start = $$"""
        set -euo pipefail
        k() { kubectl --kubeconfig={{Credential}} -n {{Namespace}} "$@"; }

        """;

    /// <summary>Acha o pod do serviço, que precisa ser um só, e o contêiner dele.</summary>
    private const string FindContainer = Start + """
        service=$1 workload=$2
        pod=$(k get pods -l "app=$service" -o jsonpath='{.items[*].metadata.name}')
        [[ $(wc -w <<< "$pod") == 1 ]] || { echo "esperava um $service no ar, e há: $pod" >&2; exit 1; }
        container=$(k get pod "$pod" -o jsonpath='{.status.containerStatuses[0].containerID}')
        container=${container#containerd://}

        """;

    /// <summary>
    /// A ordem importa. Morto antes de o cluster querer zero cópias, o processo seria religado na hora. Por isso o pod
    /// é marcado para sair, e o SIGKILL chega nos 5 segundos em que ele ainda trabalha normalmente (preStop).
    /// </summary>
    private const string KillScript = FindContainer + """
        k scale "$workload" --replicas=0 > /dev/null
        until [[ -n $(k get pod "$pod" -o jsonpath='{.metadata.deletionTimestamp}') ]]; do sleep 0.05; done
        ctr -n k8s.io task kill -s SIGKILL "$container"
        # O contêiner morto só é apagado quando o preStop termina. Até lá, dá para ler como ele saiu.
        until state=$(crictl inspect -o go-template --template '{{.status.state}} {{.status.exitCode}}' "$container") || exit 1
          [[ $state == CONTAINER_EXITED* ]]; do sleep 0.1; done
        echo "${state#* }"
        """;

    /// <summary>
    /// Uma revisão nova com a mesma imagem. O pod antigo some junto com o código de saída, então suas mudanças são
    /// anotadas desde antes. O cluster marca a hora limite dele, e não a do pedido: a diferença é o prazo (grace).
    /// </summary>
    private const string UpdateScript = FindContainer + """
        changes=$(mktemp)
        k get pod "$pod" --watch -o jsonpath='{.metadata.deletionTimestamp} {.metadata.deletionGracePeriodSeconds} {.status.containerStatuses[0].state.terminated.exitCode} {.status.containerStatuses[0].state.terminated.finishedAt}{"\n"}' > "$changes" &
        trap 'kill %1; rm "$changes"' EXIT
        k rollout restart "$workload" > /dev/null
        k rollout status "$workload" --timeout=150s > /dev/null
        k wait --for=delete "pod/$pod" --timeout=90s > /dev/null
        # A primeira anotação tem a hora do pedido. Na última, o cluster já trocou o prazo por zero.
        read -r limit grace _ <<< "$(awk 'NF >= 2' "$changes" | head -1)"
        read -r _ _ code finished <<< "$(awk 'NF == 4' "$changes" | tail -1)"
        [[ -n $finished ]] || { echo "o cluster não informou como o $service antigo saiu" >&2; exit 1; }
        echo "$code $(( $(date -d "$finished" +%s) - $(date -d "$limit" +%s) + grace ))"
        """;

    /// <summary>O cluster guarda o último manifest aplicado. Aplicá-lo de novo desfaz o que o teste mudou.</summary>
    private const string RestoreScript = Start + """
        k apply view-last-applied "$1" -o json | k apply -f - > /dev/null
        """;

    private readonly Dictionary<string, int> _restartsByPod = [];
    private readonly HashSet<string> _killed = [];

    public string HowToStart => "a seção Kubernetes do README tem os comandos";

    public string HowToRestore => "kubectl --context kind-order-saga apply -k deploy";

    public string HowToRecreate => "kind delete cluster --name order-saga, e crie-o de novo";

    public static string[] KubectlArguments(params string[] command) =>
        ["exec", Node, "kubectl", $"--kubeconfig={Credential}", "-n", Namespace, .. command];

    // Num clone do Windows, o texto do script poderia ter CRLF, que o bash não aceita.
    public static string[] ScriptArguments(string script, params string[] arguments) =>
        ["exec", Node, "timeout", "250", "bash", "-c", script.ReplaceLineEndings("\n"), "teste", .. arguments];

    /// <inheritdoc cref="ComposeEnvironment.QueryArguments"/>
    public static string[] QueryArguments(string database, string sql) => KubectlArguments(
        "exec", "postgres-0", "--", "env", "PGOPTIONS=-c default_transaction_read_only=on",
        "psql", "-U", "postgres", "-d", database, "-v", "ON_ERROR_STOP=1", "-tAc", sql);

    public async Task<string> ApiAddressAsync(CancellationToken cancellationToken)
    {
        var (exitCode, address, _) = await Docker.RunAsync(["port", Node, "30080"], cancellationToken);

        return exitCode == 0 && address.Trim().Length > 0
            ? address.Trim()
            : throw new ChaosException($"o cluster não está no ar: {HowToStart}");
    }

    public async Task ConfigureAsync(TestSettings? settings, CancellationToken cancellationToken)
    {
        await CountRestartsAsync(cancellationToken);
        if (settings is null)
        {
            foreach (var deployment in (string[])["deployment/orders", "deployment/fake-gateway"])
            {
                await RunScriptAsync(RestoreScript, [deployment], cancellationToken);
            }
        }
        else
        {
            // Sem o -c, a variável iria também para o contêiner de preparação.
            await KubectlAsync(
                ["set", "env", "deployment/orders", "-c", "orders", $"Orders__Deadline={settings.OrderDeadline}"], cancellationToken);
            await KubectlAsync(
                [
                    "set", "env", "deployment/fake-gateway", "-c", "fake-gateway",
                    $"Gateway__Mode={settings.GatewayMode}", $"Gateway__Latency={settings.GatewayLatency}", $"Gateway__ErrorRate={settings.GatewayErrorRate}",
                ],
                cancellationToken);
        }

        foreach (var deployment in (string[])["deployment/orders", "deployment/fake-gateway"])
        {
            await KubectlAsync(["rollout", "status", deployment, "--timeout=150s"], cancellationToken);
            await KubectlAsync(["wait", deployment, "--for=jsonpath={.status.terminatingReplicas}=0", "--timeout=70s"], cancellationToken);
        }
    }

    public async Task KillAsync(string service, CancellationToken cancellationToken)
    {
        await CountRestartsAsync(cancellationToken);
        var exitCode = await RunScriptAsync(KillScript, [service, WorkloadOf(service)], cancellationToken);
        if (exitCode != "137")
        {
            throw new ChaosException($"{service} saiu com o código {exitCode}, e não com o 137 de um processo morto. A queda não provaria nada.");
        }

        _killed.Add(service);
    }

    public async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        if (_killed.Remove(service))
        {
            var running = await Docker.OutputAsync(
                [
                    "exec", Node, "crictl", "ps", "-q", "--state", "Running",
                    "--label", $"io.kubernetes.pod.namespace={Namespace}", "--label", $"io.kubernetes.container.name={service}",
                ],
                cancellationToken);
            if (running.Length > 0)
            {
                throw new ChaosException($"{service} voltou antes da hora. A queda não provaria nada.");
            }
        }

        await KubectlAsync(["scale", WorkloadOf(service), "--replicas=1"], cancellationToken);
        if (service != Broker)
        {
            // Diferente do Compose, o pod novo ainda passa pela preparação. A volta do RabbitMQ é cronometrada por quem chama.
            await KubectlAsync(["rollout", "status", WorkloadOf(service), "--timeout=150s"], cancellationToken);
        }
    }

    /// <summary>Troca o pod do serviço por um novo, sem parar de atender, e espera o antigo sair.</summary>
    public async Task<Shutdown> UpdateAsync(string service, CancellationToken cancellationToken)
    {
        await CountRestartsAsync(cancellationToken);
        var result = (await RunScriptAsync(UpdateScript, [service, WorkloadOf(service)], cancellationToken)).Split(' ');

        return new Shutdown(
            int.Parse(result[0], CultureInfo.InvariantCulture), TimeSpan.FromSeconds(int.Parse(result[1], CultureInfo.InvariantCulture)));
    }

    /// <remarks>O contador some com o pod, então cada pod visto fica anotado. É lido também antes de cada troca e queda.</remarks>
    public async Task<int> CountRestartsAsync(CancellationToken cancellationToken)
    {
        var pods = await KubectlAsync(
            [
                "get", "pods", "-l", "app in (orders,inventory,payments,fake-gateway)",
                "-o", "jsonpath={range .items[*]}{.metadata.name}|{.status.containerStatuses[0].restartCount}{\"\\n\"}{end}",
            ],
            cancellationToken);
        foreach (var row in Rows.Parse(pods))
        {
            // Um pod recém-criado ainda não tem contador.
            _restartsByPod[row[0]] = int.TryParse(row[1], CultureInfo.InvariantCulture, out var restarts) ? restarts : 0;
        }

        return _restartsByPod.Values.Sum();
    }

    public async Task<IReadOnlyList<string[]>> QueryAsync(string database, string sql, CancellationToken cancellationToken) =>
        Rows.Parse(await Docker.OutputAsync(QueryArguments(database, sql), cancellationToken));

    public Task<(int ExitCode, string Output, string Error)> RunInBrokerAsync(string[] command, CancellationToken cancellationToken) =>
        Docker.RunAsync(KubectlArguments(["exec", "rabbitmq-0", "--", .. command]), cancellationToken);

    public Task<string> LogsAsync(string service, int lines, CancellationToken cancellationToken) =>
        KubectlAsync(["logs", WorkloadOf(service), $"--tail={lines}"], cancellationToken);

    public Task<string> DatabaseLogsAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        KubectlAsync(["logs", "postgres-0", $"--since-time={since:yyyy-MM-ddTHH:mm:ssZ}"], cancellationToken);

    private static string WorkloadOf(string service) => service == Broker ? $"statefulset/{service}" : $"deployment/{service}";

    private static Task<string> KubectlAsync(string[] command, CancellationToken cancellationToken) =>
        Docker.OutputAsync(KubectlArguments(command), cancellationToken);

    private static async Task<string> RunScriptAsync(string script, string[] arguments, CancellationToken cancellationToken)
    {
        var (exitCode, output, error) = await Docker.RunAsync(ScriptArguments(script, arguments), cancellationToken);

        // O 124 vem do timeout. Sem o texto do script, que não ajudaria a entender o erro.
        return exitCode == 0
            ? output.Trim()
            : throw new ChaosException($"o script do nó falhou com {string.Join(' ', arguments)}, código {exitCode}: {error.Trim()}");
    }
}
