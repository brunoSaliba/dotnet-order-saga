using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Npgsql;
using OrderSaga.Contracts;
using OrderSaga.IntegrationTests;
using OrderSaga.Setup;
using RabbitMQ.Client;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(InfrastructureFixture))]
// Cada grupo de testes sobe o próprio ambiente. Sem limite, uma máquina com muitos núcleos subiria todos juntos, e
// o RabbitMQ sobrecarregado derruba conexões.
[assembly: Parallelization(MaxThreads = 3)]

namespace OrderSaga.IntegrationTests;

/// <summary>
/// PostgreSQL e RabbitMQ reais, montados com os mesmos arquivos do Docker Compose e já preparados
/// pelo comando <c>prepare</c> de cada serviço.
/// </summary>
public class InfrastructureFixture : IAsyncLifetime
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

    public virtual async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());
        await Task.WhenAll(Databases.Keys.Select(service =>
            ServiceProcess.RunCommandAsync(service, PrepareSettings(service), "prepare")));
    }

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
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

    /// <summary>Um produto só deste teste, com preço e saldo próprios.</summary>
    public async Task<string> CreateProductAsync(int stock, decimal price = 10m)
    {
        var sku = $"TESTE-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        await ExecuteAsync("orders", $"INSERT INTO products (sku, name, price) VALUES ({sku}, 'Produto de teste', {price})");
        await ExecuteAsync("inventory", $"INSERT INTO stock_items (sku, available) VALUES ({sku}, {stock})");

        return sku;
    }

    /// <summary>Um pedido já gravado no Orders, mas cujo comando ainda não foi enviado ao Inventory.</summary>
    public async Task<Guid> CreatePendingOrderAsync()
    {
        var id = Guid.NewGuid();
        await ExecuteAsync("orders", $"INSERT INTO orders (id, status, total, created_at, status_changed_at) VALUES ({id}, 'Pending', 10, now(), now())");
        await ExecuteAsync("orders", $"INSERT INTO order_sagas (id, status, version) VALUES ({id}, 'Pending', 0)");

        return id;
    }

    public Task<int> StockOfAsync(string sku) =>
        ScalarAsync<int>("inventory", $"SELECT available FROM stock_items WHERE sku = {sku}");

    /// <summary>
    /// Quantas mensagens de um tipo, sobre um pedido, o serviço já recebeu. O inbox guarda cada uma por alguns
    /// minutos depois de processada.
    /// </summary>
    public Task<long> ReceivedAsync<TMessage>(string database, Guid orderId) =>
        ScalarAsync<long>(database, $"""
            SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
            WHERE message_type = {typeof(TMessage).FullName!} AND position(convert_to({orderId.ToString()}, 'UTF8') IN body) > 0
            """);

    /// <summary>
    /// Quantas mensagens sobre um pedido o serviço já processou por completo. Uma que falhasse iria para as mortas
    /// ou ficaria agendada, e não contaria.
    /// </summary>
    public Task<long> HandledAsync(string database, Guid orderId) =>
        ScalarAsync<long>(database, $"""
            SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
            WHERE status = 'Handled' AND position(convert_to({orderId.ToString()}, 'UTF8') IN body) > 0
            """);

    /// <summary>O valor retido no gateway para um pedido: a soma do que foi cobrado e estornado.</summary>
    public Task<decimal> HeldAmountAsync(Guid orderId) =>
        ScalarAsync<decimal>("gateway", $"SELECT COALESCE(sum(amount), 0) FROM ledger_entries WHERE charge_key = {orderId}");

    public Task<long> LedgerEntriesAsync(Guid orderId) =>
        ScalarAsync<long>("gateway", $"SELECT count(*) FROM ledger_entries WHERE charge_key = {orderId}");

    public Task<bool> IsDeadAsync(string database, Guid messageId) =>
        ScalarAsync<bool>(database, $"SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_dead_letters WHERE id = {messageId})");

    /// <summary>O procedimento do README: reprocessa as mensagens mortas pelo mesmo erro que esta.</summary>
    public async Task ReplayAsync(string service, Guid deadMessage)
    {
        var error = await ScalarAsync<string>(
            Databases[service], $"SELECT exception_type FROM wolverine.wolverine_dead_letters WHERE id = {deadMessage}");
        await ServiceProcess.RunCommandAsync(service, RuntimeSettings(service), "storage", "replay", "-t", error);
    }

    public async Task<T> ScalarAsync<T>(string database, FormattableString sql, string role = "app")
    {
        await using var connection = await ConnectToDatabaseAsync(database, $"{database}_{role}");
        await using var command = CommandFor(connection, sql);

        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <returns>Quantas linhas mudaram.</returns>
    public async Task<int> ExecuteAsync(string database, FormattableString sql, string role = "app")
    {
        await using var connection = await ConnectToDatabaseAsync(database, $"{database}_{role}");
        await using var command = CommandFor(connection, sql);

        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Publica no lugar do Orders, com um id de mensagem novo a cada chamada.</summary>
    public Task<Guid> SendToInventoryAsync(ReserveStock command) => SendAsync(Topology.Orders, Topology.StockCommands, command);

    /// <summary>Publica uma mensagem com a credencial de um serviço e um id novo a cada chamada.</summary>
    public Task<Guid> SendAsync<TMessage>(ServiceTopology from, string queue, TMessage message)
        where TMessage : class =>
        SendAsync(from, queue, typeof(TMessage).FullName, JsonSerializer.Serialize(message, JsonSerializerOptions.Web));

    /// <summary>Publica um conteúdo qualquer com a credencial de um serviço.</summary>
    public Task<Guid> SendAsync(ServiceTopology from, string queue, string? messageType, string body) =>
        SendAsync(from, queue, Encoding.UTF8.GetBytes(body), new BasicProperties { Type = messageType, ContentType = "application/json" });

    public async Task<Guid> SendAsync(ServiceTopology from, string queue, byte[] body, BasicProperties properties)
    {
        var id = Guid.TryParse(properties.MessageId, out var chosen) ? chosen : Guid.NewGuid();
        properties.MessageId = id.ToString();
        properties.Persistent = true;
        await using var connection = await ConnectToBrokerAsync(from.Name);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            TestContext.Current.CancellationToken);
        await channel.BasicPublishAsync(
            from.Exchange,
            queue,
            mandatory: true,
            properties,
            body,
            TestContext.Current.CancellationToken);

        return id;
    }

    private static NpgsqlCommand CommandFor(NpgsqlConnection connection, FormattableString sql)
    {
        var names = Enumerable.Range(0, sql.ArgumentCount).Select(index => (object)$"@p{index}").ToArray();
#pragma warning disable CA2100 // O texto vem dos próprios testes, e cada valor vira um parâmetro.
        var command = new NpgsqlCommand(string.Format(null, sql.Format, names), connection);
#pragma warning restore CA2100
        for (var index = 0; index < sql.ArgumentCount; index++)
        {
            command.Parameters.AddWithValue($"p{index}", sql.GetArgument(index)!);
        }

        return command;
    }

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

        if (service == "Payments")
        {
            // Sem gateway, por padrão. Os testes que cobram trocam pelo endereço do deles.
            settings["Gateway:Url"] = "http://127.0.0.1:1";
        }

        return settings;
    }
}
