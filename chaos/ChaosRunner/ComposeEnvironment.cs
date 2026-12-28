using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace OrderSaga.ChaosRunner;

/// <summary>
/// O ambiente do Docker Compose deste repositório: derruba, religa e consulta. Os bancos são lidos por dentro do
/// contêiner do PostgreSQL, porque não têm porta no host.
/// </summary>
public sealed class ComposeEnvironment(string root)
{
    private const string Project = "order-saga";

    private static readonly string[] Services = ["orders", "inventory", "payments", "fake-gateway"];

    private int _earlierRestarts;

    public static ComposeEnvironment Find()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "OrderSaga.slnx")))
            {
                return new ComposeEnvironment(directory.FullName);
            }
        }

        throw new ChaosException("rode o comando dentro do repositório.");
    }

    /// <summary>
    /// O projeto e o arquivo vão sempre explícitos: as variáveis COMPOSE_PROJECT_NAME e COMPOSE_FILE do shell
    /// valeriam mais que o nome escrito no arquivo, e o teste derrubaria os contêineres de outro projeto.
    /// </summary>
    public static string[] ComposeArguments(string root, params string[] command) =>
        ["compose", "-p", Project, "-f", Path.Combine(root, "docker-compose.yml"), .. command];

    /// <summary>
    /// Cada consulta é uma sessão nova do administrador do banco, então cada uma liga o modo somente leitura. O teste
    /// só observa: se pudesse gravar, poderia esconder a falha que procura.
    /// </summary>
    public static string[] QueryArguments(string root, string database, string sql) => ComposeArguments(
        root,
        "exec", "-T", "-e", "PGOPTIONS=-c default_transaction_read_only=on",
        "postgres", "psql", "-U", "postgres", "-d", database, "-v", "ON_ERROR_STOP=1", "-tAc", sql);

    /// <summary>Aplica a configuração a serviços já criados, sem tocar nos outros.</summary>
    public Task ConfigureAsync(IReadOnlyDictionary<string, string> settings, string[] services, CancellationToken cancellationToken) =>
        DockerAsync(ComposeArguments(root, ["up", "-d", "--no-build", "--no-deps", "--wait", .. services]), cancellationToken, settings);

    /// <summary>Mata o processo sem aviso (SIGKILL), como uma queda de verdade.</summary>
    public Task KillAsync(string service, CancellationToken cancellationToken) =>
        DockerAsync(ComposeArguments(root, "kill", service), cancellationToken);

    /// <remarks>
    /// <c>docker compose start</c> também rodaria de novo o passo de preparação. Iniciar um contêiner que já está no ar
    /// não faz nada.
    /// </remarks>
    public async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        // Iniciar o contêiner zera o contador de reinícios dele.
        _earlierRestarts += await RestartsOfAsync(service, cancellationToken);
        await DockerAsync(["start", await ContainerOfAsync(service, cancellationToken)], cancellationToken);
    }

    /// <summary>Quantas vezes o Docker reiniciou um serviço que se encerrou sozinho.</summary>
    public async Task<int> CountRestartsAsync(CancellationToken cancellationToken)
    {
        var restarts = _earlierRestarts;
        foreach (var service in Services)
        {
            restarts += await RestartsOfAsync(service, cancellationToken);
        }

        return restarts;
    }

    /// <summary>Quantas conexões o PostgreSQL recusou por falta de vaga. Isso só aparece no log dele.</summary>
    public async Task<int> CountRefusedConnectionsAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var log = await DockerAsync(ComposeArguments(root, "logs", "--no-color", "--since", $"{since:O}", "postgres"), cancellationToken);

        return log.Split('\n').Count(line =>
            line.Contains("too many clients", StringComparison.Ordinal)
            || line.Contains("remaining connection slots", StringComparison.Ordinal));
    }

    /// <summary>O endereço publicado pela API, no formato <c>127.0.0.1:8080</c>.</summary>
    public async Task<string> ApiAddressAsync(CancellationToken cancellationToken)
    {
        var (exitCode, address, _) = await RunAsync(ComposeArguments(root, "port", "orders", "8080"), cancellationToken);

        return exitCode == 0 && address.Length > 0
            ? address.Trim()
            : throw new ChaosException("o Orders não está no ar. Suba o ambiente antes: docker compose up --build");
    }

    /// <summary>Mensagens nas filas, contando as entregues a um consumidor que ainda não as confirmou.</summary>
    public async Task<int> CountQueuedMessagesAsync(CancellationToken cancellationToken)
    {
        var queues = await DockerAsync(
            ComposeArguments(root, "exec", "-T", "rabbitmq", "rabbitmqctl", "-q", "list_queues", "--no-table-headers", "messages"),
            cancellationToken);

        return queues.Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(line =>
            int.TryParse(line, CultureInfo.InvariantCulture, out var count)
                ? count
                : throw new ChaosException($"o rabbitmqctl devolveu algo inesperado: {line}"));
    }

    public async Task<bool> BrokerAcceptsConnectionsAsync(CancellationToken cancellationToken)
    {
        var (exitCode, _, _) = await RunAsync(
            ComposeArguments(root, "exec", "-T", "rabbitmq", "nc", "-z", "127.0.0.1", "5672"), cancellationToken);

        return exitCode == 0;
    }

    public Task<string> LogsAsync(string service, int lines, CancellationToken cancellationToken) =>
        DockerAsync(ComposeArguments(root, "logs", "--no-color", "--tail", $"{lines}", service), cancellationToken);

    /// <summary>As linhas de uma consulta, com as colunas como texto.</summary>
    public async Task<IReadOnlyList<string[]>> QueryAsync(string database, string sql, CancellationToken cancellationToken)
    {
        var output = await DockerAsync(QueryArguments(root, database, sql), cancellationToken);

        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split('|'))];
    }

    private Task<string> ContainerOfAsync(string service, CancellationToken cancellationToken) =>
        DockerAsync(ComposeArguments(root, "ps", "-aq", service), cancellationToken);

    private async Task<int> RestartsOfAsync(string service, CancellationToken cancellationToken) => int.Parse(
        await DockerAsync(["inspect", "-f", "{{.RestartCount}}", await ContainerOfAsync(service, cancellationToken)], cancellationToken),
        CultureInfo.InvariantCulture);

    private static async Task<string> DockerAsync(
        string[] arguments, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? settings = null)
    {
        var (exitCode, output, error) = await RunAsync(arguments, cancellationToken, settings);

        return exitCode == 0 ? output.Trim() : throw new ChaosException($"docker {string.Join(' ', arguments.Take(8))}: {error.Trim()}");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string[] arguments, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? settings = null)
    {
        var start = new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var (name, value) in settings ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new ChaosException("o comando docker não iniciou.");
        // As duas saídas são lidas ao mesmo tempo: se uma enchesse, o processo pararia à espera de alguém a ler.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);

            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            // Um comando ainda em curso concorreria com a limpeza.
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }
}
