using System.Globalization;

namespace OrderSaga.ChaosRunner;

/// <summary>O que o teste muda nos serviços, com os valores no formato que eles leem.</summary>
public sealed record TestSettings(string OrderDeadline, string GatewayMode, string GatewayLatency, string GatewayErrorRate);

/// <summary>Onde o sistema roda: o Docker Compose ou o cluster local. O roteiro e as conferências são os mesmos.</summary>
public interface IEnvironment
{
    /// <summary>O que fazer se o ambiente não estiver no ar.</summary>
    string HowToStart { get; }

    /// <summary>O que fazer se o teste não conseguir devolver o ambiente ao normal.</summary>
    string HowToRestore { get; }

    /// <summary>Como começar de novo, apagando os dados.</summary>
    string HowToRecreate { get; }

    /// <summary>O endereço publicado pela API, no formato <c>127.0.0.1:8080</c>.</summary>
    Task<string> ApiAddressAsync(CancellationToken cancellationToken);

    /// <summary>Recria o Orders e o gateway com a configuração do teste ou, se ela for nula, com a normal.</summary>
    Task ConfigureAsync(TestSettings? settings, CancellationToken cancellationToken);

    /// <summary>Mata o processo sem aviso (SIGKILL), como uma queda de verdade. Ele não volta até <see cref="StartAsync"/>.</summary>
    Task KillAsync(string service, CancellationToken cancellationToken);

    /// <summary>Religa um serviço derrubado. Se ele já estiver no ar, não faz nada.</summary>
    Task StartAsync(string service, CancellationToken cancellationToken);

    /// <summary>Quantas vezes um serviço se encerrou sozinho e foi reiniciado.</summary>
    Task<int> CountRestartsAsync(CancellationToken cancellationToken);

    /// <summary>As linhas de uma consulta, com as colunas como texto, numa sessão que não pode gravar.</summary>
    Task<IReadOnlyList<string[]>> QueryAsync(string database, string sql, CancellationToken cancellationToken);

    /// <summary>Roda um comando dentro do contêiner do RabbitMQ.</summary>
    Task<(int ExitCode, string Output, string Error)> RunInBrokerAsync(string[] command, CancellationToken cancellationToken);

    Task<string> LogsAsync(string service, int lines, CancellationToken cancellationToken);

    Task<string> DatabaseLogsAsync(DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>O que se lê do mesmo jeito nos dois ambientes.</summary>
internal static class EnvironmentExtensions
{
    /// <summary>Mensagens nas filas, contando as entregues a um consumidor que ainda não as confirmou.</summary>
    public static async Task<int> CountQueuedMessagesAsync(this IEnvironment environment, CancellationToken cancellationToken)
    {
        var (exitCode, queues, error) = await environment.RunInBrokerAsync(
            ["rabbitmqctl", "-q", "list_queues", "--no-table-headers", "messages"], cancellationToken);
        if (exitCode != 0)
        {
            throw new ChaosException($"rabbitmqctl: {error.Trim()}");
        }

        return queues.Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(line =>
            int.TryParse(line, CultureInfo.InvariantCulture, out var count)
                ? count
                : throw new ChaosException($"o rabbitmqctl devolveu algo inesperado: {line}"));
    }

    public static async Task<bool> BrokerAcceptsConnectionsAsync(this IEnvironment environment, CancellationToken cancellationToken) =>
        (await environment.RunInBrokerAsync(["nc", "-z", "127.0.0.1", "5672"], cancellationToken)).ExitCode == 0;

    /// <summary>Quantas conexões o PostgreSQL recusou por falta de vaga. Isso só aparece no log dele.</summary>
    public static async Task<int> CountRefusedConnectionsAsync(
        this IEnvironment environment, DateTimeOffset since, CancellationToken cancellationToken) =>
        (await environment.DatabaseLogsAsync(since, cancellationToken)).Split('\n').Count(line =>
            line.Contains("too many clients", StringComparison.Ordinal)
            || line.Contains("remaining connection slots", StringComparison.Ordinal));
}
