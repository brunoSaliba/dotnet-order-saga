using System.Diagnostics;
using System.Globalization;

namespace OrderSaga.ChaosRunner;

/// <summary>
/// O roteiro: com pedidos chegando, derruba o Payments e depois o RabbitMQ, religa os dois e confere tudo. No Kubernetes,
/// antes disso, atualiza os três serviços. No Compose não há o que provar: ele para o serviço antigo antes de subir o novo.
/// </summary>
public sealed class Scenario(IEnvironment environment)
{
    private const string Payments = "payments";
    private const string Broker = "rabbitmq";
    private const int BurstSize = 60;
    private const int UnitsPerRun = 700;
    private const int ShownProblems = 20;

    /// <summary>Mais que o prazo do pedido e que o minuto que o Wolverine leva para dar por morto o processo que caiu.</summary>
    private static readonly TimeSpan PaymentsOutage = TimeSpan.FromSeconds(75);

    /// <summary>Bem menos que o prazo, para nenhum pedido vencer antes de o estoque decidir a reserva.</summary>
    private static readonly TimeSpan BrokerOutage = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Sobra para um pedido normal, que termina em segundos. Um que perdeu uma mensagem ainda estará aberto ou terá sido
    /// cancelado pelo prazo, e os dois casos são apontados.
    /// </summary>
    private static readonly TimeSpan OrdersAfterUpdatesLimit = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// O prazo curto força cancelamentos com estorno, que com os 5 minutos normais quase não aconteceriam. A lentidão
    /// deixa cobranças em curso na hora da queda.
    /// </summary>
    private static readonly TestSettings Settings = new(
        OrderDeadline: "00:01:00", GatewayMode: "Approve", GatewayLatency: "00:00:00.5", GatewayErrorRate: "0.1");

    /// <summary>Os recriados no começo e no fim do teste.</summary>
    private static readonly string[] ConfiguredServices = ["orders", "fake-gateway"];

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;

    /// <returns>Se todas as conferências passaram.</returns>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        var address = await environment.ApiAddressAsync(cancellationToken);
        using var api = new HttpClient { BaseAddress = new Uri($"http://{address}"), Timeout = TimeSpan.FromSeconds(10) };

        var before = await PrepareAsync(api, cancellationToken);
        var (passed, restored) = (false, false);
        try
        {
            Say("Orders e gateway recriados com prazo de 1 minuto, resposta em 0,5 segundo e 10% de erros");
            await environment.ConfigureAsync(Settings, cancellationToken);
            if (!await WaitAsync(() => IsReadyAsync(api, cancellationToken), TimeSpan.FromMinutes(1), cancellationToken))
            {
                throw new ChaosException("o Orders não voltou depois de recriado.");
            }

            // Só agora: recriar um contêiner zera o contador dele.
            before = before with { Restarts = await environment.CountRestartsAsync(cancellationToken) };
            passed = await RunAsync(new Load(api), before, cancellationToken);
        }
        finally
        {
            restored = await RestoreAsync();
        }

        return passed && restored;
    }

    /// <summary>Um passo que falha não impede os outros, nem esconde o erro que interrompeu o teste.</summary>
    private async Task<bool> RestoreAsync()
    {
        Say("Devolvendo o ambiente ao normal");
        var restored = true;
        foreach (var step in (Func<Task>[])
        [
            () => environment.StartAsync(Broker, CancellationToken.None),
            () => environment.StartAsync(Payments, CancellationToken.None),
            () => environment.ConfigureAsync(settings: null, CancellationToken.None),
        ])
        {
            try
            {
                await step();
            }
            catch (ChaosException error)
            {
                Console.WriteLine($"O ambiente não voltou ao normal. Rode: {environment.HowToRestore}. Motivo: {error.Message}");
                restored = false;
            }
        }

        return restored;
    }

    private async Task<Snapshot> PrepareAsync(HttpClient api, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(api, cancellationToken))
        {
            throw new ChaosException($"a API não responde em {api.BaseAddress}. Suba o ambiente antes: {environment.HowToStart}");
        }

        if (await environment.QueryAsync("orders", "SHOW transaction_read_only", cancellationToken) is not [["on"]])
        {
            throw new ChaosException("a consulta aos bancos não está em modo somente leitura.");
        }

        // Um pedido antigo que terminasse no meio do teste mudaria a conta do estoque.
        var ended = await WaitAsync(
            async () => await Snapshot.CountOpenOrdersAsync(environment, cancellationToken) == 0
                && await Snapshot.CountUnprocessedAsync(environment, cancellationToken) == 0,
            TimeSpan.FromMinutes(6), cancellationToken);
        if (!ended)
        {
            throw new ChaosException("há pedidos ou mensagens de antes do teste que não terminam.");
        }

        var before = await Snapshot.ReadAsync(environment, _start, cancellationToken);
        foreach (var sku in Load.Skus.Where(sku => before.Stock.GetValueOrDefault(sku) < UnitsPerRun))
        {
            throw new ChaosException(
                $"restam {before.Stock.GetValueOrDefault(sku)} unidades de {sku}, e o teste precisa de {UnitsPerRun}. Recrie o ambiente (apaga os dados): {environment.HowToRecreate}");
        }

        return before;
    }

    private async Task<bool> RunAsync(Load load, Snapshot before, CancellationToken cancellationToken)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            return await PlayAsync(load, before, abort.Token);
        }
        finally
        {
            // Se um passo falhar, os clientes não continuam enviando durante a limpeza.
            await abort.CancelAsync();
        }
    }

    private async Task<bool> PlayAsync(Load load, Snapshot before, CancellationToken cancellationToken)
    {
        using var stopSending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Say("Clientes enviando 3 pedidos por segundo");
        var sending = load.RunAsync(stopSending.Token, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);

        var (updates, updateProblems) = environment is KubernetesEnvironment cluster
            ? await UpdateServicesAsync(cluster, load, cancellationToken)
            : ([], []);

        var interrupted = await KillPaymentsDuringChargesAsync(load, cancellationToken);
        Say($"Payments derrubado com {interrupted.Count} cobranças feitas e ainda sem resultado gravado");
        await Task.Delay(PaymentsOutage, cancellationToken);
        load.Phase = Phase.Normal;
        await environment.StartAsync(Payments, cancellationToken);
        Say("Payments religado");
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);

        await environment.KillAsync(Broker, cancellationToken);
        load.Phase = Phase.BrokerDown;
        Say("RabbitMQ derrubado");
        await Task.Delay(BrokerOutage, cancellationToken);
        load.Phase = Phase.Normal;
        await environment.StartAsync(Broker, cancellationToken);
        var recovery = Stopwatch.StartNew();
        Say("RabbitMQ religado");
        if (!await WaitAsync(() => environment.BrokerAcceptsConnectionsAsync(cancellationToken), RecoveryLimit, cancellationToken))
        {
            await PrintLogsAsync([Broker, .. ConfiguredServices], cancellationToken);
            throw new ChaosException("o RabbitMQ não voltou em 5 minutos.");
        }

        var brokerReady = recovery.Elapsed;

        var remaining = TimeSpan.FromSeconds(20) - recovery.Elapsed;
        await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellationToken);
        await stopSending.CancelAsync();
        await sending;
        Say($"{load.Accepted.Count} pedidos aceitos. Esperando todos terminarem");

        await WaitAsync(
            async () => await Snapshot.CountOpenOrdersAsync(environment, cancellationToken) == 0,
            RecoveryLimit - recovery.Elapsed, cancellationToken);
        var allEnded = recovery.Elapsed;
        var quiet = await WaitUntilQuietAsync(RecoveryLimit - recovery.Elapsed, cancellationToken);

        var after = await Snapshot.ReadAsync(environment, _start, cancellationToken);
        // Vale a espera, e não esta leitura: os prazos dos últimos pedidos vencem agora e são tratados num instante.
        after = after with { Unprocessed = quiet ? 0 : Math.Max(1, after.Unprocessed) };
        var result = new Result(load, updates, before, after, interrupted, brokerReady, allEnded);
        Print(result);
        List<Problem> problems = [.. updateProblems, .. FindProblems(result)];
        if (problems.Count == 0)
        {
            Console.WriteLine("\nPASSOU: nenhum pedido perdido, nenhuma cobrança em dobro, nenhum valor retido em pedido cancelado.");
            return true;
        }

        await ExplainAsync(problems, cancellationToken);

        return false;
    }

    /// <summary>
    /// Atualiza um serviço por vez, com pedidos chegando, e confere os pedidos antes de qualquer queda. Depois delas, um
    /// pedido cancelado seria normal, e uma mensagem perdida aqui passaria despercebida.
    /// </summary>
    private async Task<(IReadOnlyList<Update> Updates, IReadOnlyList<Problem> Problems)> UpdateServicesAsync(
        KubernetesEnvironment cluster, Load load, CancellationToken cancellationToken)
    {
        var updates = new List<Update>();
        load.Phase = Phase.Updating;
        foreach (var service in (string[])["orders", Payments, "inventory"])
        {
            var (accepted, failed) = (load.Accepted.Count, load.FailedAttempts);
            var shutdown = await cluster.UpdateAsync(service, cancellationToken);
            var update = new Update(service, load.Accepted.Count - accepted, load.FailedAttempts - failed, shutdown);
            updates.Add(update);
            Say($"{service} atualizado: {update.Accepted} pedidos aceitos e {update.FailedAttempts} chamadas com falha. O antigo saiu em {Seconds(shutdown.Duration)}");
        }

        load.Phase = Phase.Normal;
        var orders = load.AcceptedDuring(Phase.Updating);
        await WaitAsync(
            async () => !(await Snapshot.ReadOpenOrdersAsync(environment, cancellationToken)).Overlaps(orders),
            OrdersAfterUpdatesLimit, cancellationToken);
        var after = await Snapshot.ReadAsync(environment, _start, cancellationToken);

        return (updates, Verification.FindUpdateProblems(updates, orders, after));
    }

    /// <summary>
    /// Mata o Payments no meio de cobranças. A rajada de pedidos o mantém ocupado; se mesmo assim nenhuma cobrança
    /// estava em curso, tenta de novo.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> KillPaymentsDuringChargesAsync(Load load, CancellationToken cancellationToken)
    {
        const string pendingPayments = "SELECT order_id FROM payments WHERE status = 'Pending'";
        for (var attempt = 1; ; attempt++)
        {
            load.SendBurst(BurstSize, cancellationToken);
            await WaitAsync(
                async () => (await environment.QueryAsync(Payments, pendingPayments, cancellationToken)).Count > 0,
                TimeSpan.FromSeconds(10), cancellationToken);
            await environment.KillAsync(Payments, cancellationToken);
            load.Phase = Phase.PaymentsDown;

            var pending = await environment.QueryAsync(Payments, pendingPayments, cancellationToken);
            var charged = await environment.QueryAsync("gateway", "SELECT charge_key FROM ledger_entries WHERE type = 'Charge'", cancellationToken);
            var interrupted = pending.Select(row => row[0]).Intersect(charged.Select(row => row[0])).Select(Guid.Parse).ToHashSet();
            if (interrupted.Count > 0 || attempt == 3)
            {
                return interrupted;
            }

            Say("Nenhuma cobrança estava em curso. Tentando de novo");
            load.Phase = Phase.Normal;
            await environment.StartAsync(Payments, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>Espera duas leituras seguidas sem mensagem por tratar: entre dois serviços, ela pode estar só no RabbitMQ.</summary>
    private Task<bool> WaitUntilQuietAsync(TimeSpan limit, CancellationToken cancellationToken) => WaitAsync(
        async () =>
        {
            if (await Snapshot.CountUnprocessedAsync(environment, cancellationToken) > 0)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);

            return await Snapshot.CountUnprocessedAsync(environment, cancellationToken) == 0;
        },
        limit, cancellationToken);

    /// <summary>Os defeitos do sistema e também o que faria o teste passar sem ter provado nada.</summary>
    private static List<Problem> FindProblems(Result result)
    {
        var load = result.Load;
        List<Problem> problems =
        [
            .. load.Unanswered.Select(failure => new Problem(null, $"um pedido ficou sem resposta da API ({failure}), e não se sabe se existe")),
            .. Verification.FindProblems(result.Before, result.After, load.Accepted, load.AcceptedDuring(Phase.BrokerDown)),
        ];
        AddIfMissing(result.Interrupted.Count, "nenhuma cobrança estava em curso quando o Payments caiu");
        AddIfMissing(load.AcceptedDuring(Phase.BrokerDown).Count, "nenhum pedido foi aceito com o RabbitMQ fora do ar");
        AddIfMissing(result.Confirmed, "nenhum pedido foi confirmado");
        AddIfMissing(result.Refunded, "nenhum pedido cancelado teve estorno");

        return problems;

        void AddIfMissing(int count, string description)
        {
            if (count == 0)
            {
                problems.Add(new Problem(null, $"o teste não provou nada: {description}"));
            }
        }
    }

    private static void Print(Result result)
    {
        var load = result.Load;
        var updates = string.Concat(result.Updates.Select(update =>
            $"\n| Aceitos na atualização de {update.Service}, e chamadas com falha | {update.Accepted}, {update.FailedAttempts} |"));
        Console.WriteLine($"""

            | Resultado | |
            |---|---|
            | Pedidos aceitos | {load.Accepted.Count} |{updates}
            | Aceitos com o Payments fora do ar | {load.AcceptedDuring(Phase.PaymentsDown).Count} |
            | Aceitos com o RabbitMQ fora do ar | {load.AcceptedDuring(Phase.BrokerDown).Count} |
            | Chamadas à API que falharam | {load.FailedAttempts} |
            | Cobranças em curso quando o Payments caiu | {result.Interrupted.Count} |
            | Confirmados | {result.Confirmed} |
            | Cancelados com cobrança estornada | {result.Refunded} |
            | Cancelados sem cobrança | {result.Cancelled - result.Refunded} |
            | Mensagens mortas | {result.After.DeadMessages.Except(result.Before.DeadMessages).Count()} |
            | Conexões recusadas pelo PostgreSQL | {result.After.RefusedConnections} |
            | Da volta do RabbitMQ até ele aceitar conexões | {Seconds(result.BrokerReady)} |
            | Da volta do RabbitMQ até o último pedido terminar | {Seconds(result.AllEnded)} |
            """);
    }

    private async Task ExplainAsync(List<Problem> problems, CancellationToken cancellationToken)
    {
        Console.WriteLine($"\nFALHOU: {problems.Count} problemas");
        foreach (var problem in problems.Take(ShownProblems))
        {
            Console.WriteLine(problem.OrderId is { } id ? $"- {id} {problem.Description}" : $"- {problem.Description}");
        }

        var shown = problems.Take(ShownProblems).Select(problem => problem.OrderId).ToHashSet();
        var timeline = await environment.QueryAsync(
            "orders", "SELECT order_id, status, occurred_at FROM order_timeline ORDER BY occurred_at", cancellationToken);
        foreach (var order in timeline.GroupBy(row => Guid.Parse(row[0])).Where(order => shown.Contains(order.Key)))
        {
            Console.WriteLine($"{order.Key}: {string.Join(", ", order.Select(row => $"{row[1]} {row[2]}"))}");
        }

        await PrintLogsAsync(ConfiguredServices, cancellationToken);
    }

    /// <summary>Recriar os serviços, ao devolver o ambiente ao normal, apaga os logs deles.</summary>
    private async Task PrintLogsAsync(IEnumerable<string> services, CancellationToken cancellationToken)
    {
        foreach (var service in services)
        {
            Console.WriteLine($"\nÚltimos logs de {service}:\n{await environment.LogsAsync(service, lines: 100, cancellationToken)}");
        }
    }

    private static async Task<bool> IsReadyAsync(HttpClient api, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await api.GetAsync("/health/ready", cancellationToken);

            return response.IsSuccessStatusCode;
        }
        // O timeout do HttpClient também chega como cancelamento.
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> WaitAsync(Func<Task<bool>> condition, TimeSpan limit, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > limit)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        return true;
    }

    private static string Seconds(TimeSpan time) => string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:0} s");

    private void Say(string message) => Console.WriteLine($"{_clock.Elapsed:mm\\:ss} {message}");

    private sealed record Result(
        Load Load, IReadOnlyList<Update> Updates, Snapshot Before, Snapshot After, IReadOnlySet<Guid> Interrupted, TimeSpan BrokerReady, TimeSpan AllEnded)
    {
        private readonly Dictionary<Guid, string> _statuses = After.Orders.ToDictionary(order => order.Id, order => order.Status);

        public int Confirmed => Load.Accepted.Count(id => _statuses.GetValueOrDefault(id) == "Confirmed");

        public int Cancelled => Load.Accepted.Count(id => _statuses.GetValueOrDefault(id) == "Cancelled");

        public int Refunded => After.Ledger.Count(entry => entry.Type == "Refund" && Load.Accepted.Contains(entry.Key));
    }
}
