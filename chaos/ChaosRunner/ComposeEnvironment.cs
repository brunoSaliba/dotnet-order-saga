using System.Globalization;

namespace OrderSaga.ChaosRunner;

/// <summary>
/// O ambiente do Docker Compose deste repositório. Os bancos são lidos por dentro do contêiner do PostgreSQL, porque
/// não têm porta no host.
/// </summary>
public sealed class ComposeEnvironment(string root) : IEnvironment
{
    private const string Project = "order-saga";

    private static readonly string[] Services = ["orders", "inventory", "payments", "fake-gateway"];

    private int _earlierRestarts;
    private string? _apiPort;

    public string HowToStart => "docker compose up --build";

    public string HowToRestore => "docker compose up -d";

    public string HowToRecreate => "docker compose down -v";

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

    public async Task<string> ApiAddressAsync(CancellationToken cancellationToken)
    {
        var (exitCode, output, _) = await Docker.RunAsync(ComposeArguments(root, "port", "orders", "8080"), cancellationToken);
        var address = output.Trim();
        if (exitCode != 0 || address.Length == 0)
        {
            throw new ChaosException($"o Orders não está no ar. Suba o ambiente antes: {HowToStart}");
        }

        _apiPort = address.Split(':')[^1];

        return address;
    }

    public Task ConfigureAsync(TestSettings? settings, CancellationToken cancellationToken)
    {
        // Recriar o Orders sem a porta de antes publicaria a API na porta padrão.
        var variables = _apiPort is null ? [] : new Dictionary<string, string> { ["ORDERS_PORT"] = _apiPort };
        if (settings is not null)
        {
            variables["ORDERS_DEADLINE"] = settings.OrderDeadline;
            variables["GATEWAY_MODE"] = settings.GatewayMode;
            variables["GATEWAY_LATENCY"] = settings.GatewayLatency;
            variables["GATEWAY_ERROR_RATE"] = settings.GatewayErrorRate;
        }

        return Docker.OutputAsync(
            ComposeArguments(root, "up", "-d", "--no-build", "--no-deps", "--wait", "orders", "fake-gateway"), cancellationToken, variables);
    }

    public Task KillAsync(string service, CancellationToken cancellationToken) =>
        Docker.OutputAsync(ComposeArguments(root, "kill", service), cancellationToken);

    /// <remarks>
    /// <c>docker compose start</c> também rodaria de novo o passo de preparação. Iniciar um contêiner que já está no ar
    /// não faz nada.
    /// </remarks>
    public async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        // Iniciar o contêiner zera o contador de reinícios dele.
        _earlierRestarts += await RestartsOfAsync(service, cancellationToken);
        await Docker.OutputAsync(["start", await ContainerOfAsync(service, cancellationToken)], cancellationToken);
    }

    public async Task<int> CountRestartsAsync(CancellationToken cancellationToken)
    {
        var restarts = _earlierRestarts;
        foreach (var service in Services)
        {
            restarts += await RestartsOfAsync(service, cancellationToken);
        }

        return restarts;
    }

    public async Task<IReadOnlyList<string[]>> QueryAsync(string database, string sql, CancellationToken cancellationToken) =>
        Rows.Parse(await Docker.OutputAsync(QueryArguments(root, database, sql), cancellationToken));

    public Task<(int ExitCode, string Output, string Error)> RunInBrokerAsync(string[] command, CancellationToken cancellationToken) =>
        Docker.RunAsync(ComposeArguments(root, ["exec", "-T", "rabbitmq", .. command]), cancellationToken);

    public Task<string> LogsAsync(string service, int lines, CancellationToken cancellationToken) =>
        Docker.OutputAsync(ComposeArguments(root, "logs", "--no-color", "--tail", $"{lines}", service), cancellationToken);

    public Task<string> DatabaseLogsAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        Docker.OutputAsync(ComposeArguments(root, "logs", "--no-color", "--since", $"{since:O}", "postgres"), cancellationToken);

    private Task<string> ContainerOfAsync(string service, CancellationToken cancellationToken) =>
        Docker.OutputAsync(ComposeArguments(root, "ps", "-aq", service), cancellationToken);

    private async Task<int> RestartsOfAsync(string service, CancellationToken cancellationToken) => int.Parse(
        await Docker.OutputAsync(["inspect", "-f", "{{.RestartCount}}", await ContainerOfAsync(service, cancellationToken)], cancellationToken),
        CultureInfo.InvariantCulture);
}
