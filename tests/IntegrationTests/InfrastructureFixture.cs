using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Npgsql;
using OrderSaga.IntegrationTests;
using OrderSaga.Setup;
using RabbitMQ.Client;

[assembly: AssemblyFixture(typeof(InfrastructureFixture))]

namespace OrderSaga.IntegrationTests;

/// <summary>
/// PostgreSQL e RabbitMQ reais, montados com os mesmos arquivos do Docker Compose e já preparados
/// pelo comando <c>prepare</c> de cada serviço.
/// </summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    private const int PostgresPort = 5432;
    private const int RabbitPort = 5672;

    /// <summary>Pasta do projeto, usuários do banco e do broker (quando o serviço usa mensagens).</summary>
    public static readonly IReadOnlyDictionary<string, string> Databases = new Dictionary<string, string>
    {
        ["Orders"] = "orders",
        ["Inventory"] = "inventory",
        ["Payments"] = "payments",
        ["FakeGateway"] = "gateway",
    };

    private readonly string _secrets = Path.Combine(Path.GetTempPath(), $"order-saga-{Guid.NewGuid():N}");
    private readonly IContainer _postgres;
    private readonly IContainer _rabbit;

    public InfrastructureFixture()
    {
        LocalSecrets.Create(_secrets);

        _postgres = MountSecrets(new ContainerBuilder(ComposeFile.ImageOf("postgres")), name => !name.StartsWith("rabbitmq", StringComparison.Ordinal))
            .WithCommand(ComposeFile.CommandOf("postgres"))
            .WithEnvironment("POSTGRES_PASSWORD_FILE", "/run/secrets/postgres_password")
            .WithBindMount(Repository.PathTo("deploy", "postgres", "init.sh"), "/docker-entrypoint-initdb.d/init.sh", AccessMode.ReadOnly)
            .WithPortBinding(PostgresPort, assignRandomHostPort: true)
            // Durante a inicialização o servidor só atende pelo socket; por TCP, só depois de pronto.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", "postgres"))
            .Build();

        _rabbit = CreateBroker();
    }

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());
        await Task.WhenAll(Databases.Keys.Select(service =>
            ServiceProcess.RunCommandAsync(service, PrepareSettings(service), "prepare")));
    }

    public async ValueTask DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await _rabbit.DisposeAsync();
        Directory.Delete(_secrets, recursive: true);
    }

    public async Task<string> DatabaseLogAsync()
    {
        var (output, error) = await _postgres.GetLogsAsync();
        return output + error;
    }

    /// <summary>O broker deste ambiente, para o teste que precisa pará-lo e ligá-lo de novo.</summary>
    public IContainer Broker => _rabbit;

    public string Secret(string name) => File.ReadAllText(Path.Combine(_secrets, name));

    /// <summary>A configuração que o serviço recebe em execução, com os usuários de menor permissão.</summary>
    public Dictionary<string, string> RuntimeSettings(string service, IContainer? broker = null) =>
        SettingsFor(service, "app", Databases[service], broker);

    /// <summary>A configuração do comando <c>prepare</c>, com os usuários que podem criar tabelas e filas.</summary>
    public Dictionary<string, string> PrepareSettings(string service, IContainer? broker = null) =>
        SettingsFor(service, "owner", LocalSecrets.Provisioner, broker);

    /// <summary>Um broker à parte, com os mesmos usuários, para testes que precisam derrubá-lo.</summary>
    public IContainer CreateBroker() =>
        MountSecrets(new ContainerBuilder(ComposeFile.ImageOf("rabbitmq")), name => name == LocalSecrets.RabbitDefinitionsFile)
            .WithBindMount(Repository.PathTo("deploy", "rabbitmq", "rabbitmq.conf"), "/etc/rabbitmq/conf.d/20-order-saga.conf", AccessMode.ReadOnly)
            // Porta fixa: a aleatória mudaria ao religar o broker, e um serviço em execução não o acharia mais.
            .WithPortBinding(ServiceProcess.FreePort(), RabbitPort)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("nc", "-z", "127.0.0.1", $"{RabbitPort}"))
            .Build();

    public async Task<NpgsqlConnection> ConnectToDatabaseAsync(string database, string username)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = _postgres.Hostname,
            Port = _postgres.GetMappedPublicPort(PostgresPort),
            Database = database,
            Username = username,
            Password = Secret($"{username}_password"),
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync();

        return connection;
    }

    public Task<IConnection> ConnectToBrokerAsync(string username) => new ConnectionFactory
    {
        HostName = _rabbit.Hostname,
        Port = _rabbit.GetMappedPublicPort(RabbitPort),
        UserName = username,
        Password = Secret($"rabbitmq_{username}_password"),
    }.CreateConnectionAsync();

    // Arquivo por arquivo, como o Compose faz: a pasta é fechada para outros usuários.
    private ContainerBuilder MountSecrets(ContainerBuilder container, Func<string, bool> filter) =>
        Directory.EnumerateFiles(_secrets)
            .Where(path => filter(Path.GetFileName(path)))
            .Aggregate(container, (builder, path) =>
                builder.WithBindMount(path, $"/run/secrets/{Path.GetFileName(path)}", AccessMode.ReadOnly));

    private Dictionary<string, string> SettingsFor(string service, string databaseRole, string brokerUser, IContainer? broker)
    {
        broker ??= _rabbit;
        var database = Databases[service];
        var settings = new Dictionary<string, string>
        {
            ["Database:Host"] = _postgres.Hostname,
            ["Database:Port"] = $"{_postgres.GetMappedPublicPort(PostgresPort)}",
            ["Database:Name"] = database,
            ["Database:Username"] = $"{database}_{databaseRole}",
            ["Database:Password"] = Secret($"{database}_{databaseRole}_password"),
        };
        if (service != "FakeGateway")
        {
            settings["Messaging:Host"] = broker.Hostname;
            settings["Messaging:Port"] = $"{broker.GetMappedPublicPort(RabbitPort)}";
            settings["Messaging:Username"] = brokerUser;
            settings["Messaging:Password"] = Secret($"rabbitmq_{brokerUser}_password");
        }

        return settings;
    }
}
