using System.Globalization;

namespace OrderSaga.ChaosRunner;

public sealed record OrderRow(Guid Id, string Status, decimal Total)
{
    public bool HasEnded => Status is "Confirmed" or "Cancelled";
}

public sealed record OrderItemRow(Guid OrderId, string Sku, int Quantity);

/// <param name="Items">Quantos itens foram baixados. Continuam na tabela depois da devolução.</param>
public sealed record ReservationRow(Guid OrderId, string Status, int Items);

/// <param name="Amount">Positivo na cobrança e negativo no estorno.</param>
public sealed record LedgerRow(Guid Key, string Type, decimal Amount);

/// <summary>O que os quatro bancos guardam num instante, e o que o ambiente diz dos contêineres.</summary>
/// <param name="DeadMessages">Uma linha por mensagem morta: serviço, id e tipo.</param>
/// <param name="Unprocessed">Mensagens que ainda precisam ser enviadas ou tratadas.</param>
/// <param name="RefusedConnections">Conexões que o PostgreSQL recusou por falta de vaga desde o início do teste.</param>
/// <param name="Restarts">Quantas vezes um serviço se encerrou sozinho e foi reiniciado.</param>
public sealed record Snapshot(
    IReadOnlyList<OrderRow> Orders,
    IReadOnlyList<OrderItemRow> Items,
    IReadOnlyList<ReservationRow> Reservations,
    IReadOnlyList<LedgerRow> Ledger,
    IReadOnlyDictionary<string, int> Stock,
    IReadOnlyList<string> DeadMessages,
    int Unprocessed,
    int RefusedConnections,
    int Restarts)
{
    private static readonly string[] Services = ["orders", "inventory", "payments"];

    // As tabelas vêm inteiras: centenas de ids não caberiam na linha de comando do Windows.
    public static async Task<Snapshot> ReadAsync(
        IEnvironment environment, DateTimeOffset testStart, CancellationToken cancellationToken)
    {
        var orders = await environment.QueryAsync("orders", "SELECT id, status, total FROM orders", cancellationToken);
        var items = await environment.QueryAsync("orders", "SELECT order_id, sku, quantity FROM order_items", cancellationToken);
        var reservations = await environment.QueryAsync(
            "inventory",
            "SELECT r.order_id, r.status, count(i.id) FROM reservations r LEFT JOIN reservation_items i ON i.order_id = r.order_id GROUP BY r.order_id, r.status",
            cancellationToken);
        var ledger = await environment.QueryAsync("gateway", "SELECT charge_key, type, amount FROM ledger_entries", cancellationToken);
        var stock = await environment.QueryAsync("inventory", "SELECT sku, available FROM stock_items", cancellationToken);
        var dead = new List<string>();
        foreach (var service in Services)
        {
            var rows = await environment.QueryAsync(
                service, "SELECT id, message_type FROM wolverine.wolverine_dead_letters", cancellationToken);
            dead.AddRange(rows.Select(row => $"{service}: {row[1]} {row[0]}"));
        }

        return new Snapshot(
            [.. orders.Select(row => new OrderRow(Guid.Parse(row[0]), row[1], Money(row[2])))],
            [.. items.Select(row => new OrderItemRow(Guid.Parse(row[0]), row[1], Number(row[2])))],
            [.. reservations.Select(row => new ReservationRow(Guid.Parse(row[0]), row[1], Number(row[2])))],
            [.. ledger.Select(row => new LedgerRow(Guid.Parse(row[0]), row[1], Money(row[2])))],
            stock.ToDictionary(row => row[0], row => Number(row[1])),
            dead,
            await CountUnprocessedAsync(environment, cancellationToken),
            await environment.CountRefusedConnectionsAsync(testStart, cancellationToken),
            await environment.CountRestartsAsync(cancellationToken));
    }

    public static async Task<int> CountOpenOrdersAsync(IEnvironment environment, CancellationToken cancellationToken) =>
        (await ReadOpenOrdersAsync(environment, cancellationToken)).Count;

    public static async Task<IReadOnlySet<Guid>> ReadOpenOrdersAsync(IEnvironment environment, CancellationToken cancellationToken) =>
        (await environment.QueryAsync("orders", "SELECT id FROM orders WHERE status NOT IN ('Confirmed', 'Cancelled')", cancellationToken))
            .Select(row => Guid.Parse(row[0])).ToHashSet();

    /// <remarks>
    /// Conta as filas do RabbitMQ, o outbox e o inbox. O inbox guarda as mensagens tratadas por alguns minutos.
    /// Prazos e lembretes ficam agendados mesmo depois de o pedido terminar. Qualquer outra mensagem agendada é uma
    /// nova tentativa, e ainda falta tratá-la.
    /// </remarks>
    public static async Task<int> CountUnprocessedAsync(IEnvironment environment, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT (SELECT count(*) FROM wolverine.wolverine_outgoing_envelopes)
              + (SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
                 WHERE status = 'Incoming' OR (status = 'Scheduled' AND message_type NOT IN
                   ('OrderSaga.Orders.Ordering.OrderDeadline', 'OrderSaga.Orders.Ordering.CancellationReminder')))
            """;
        var total = await environment.CountQueuedMessagesAsync(cancellationToken);
        foreach (var service in Services)
        {
            total += Number((await environment.QueryAsync(service, sql, cancellationToken))[0][0]);
        }

        return total;
    }

    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);

    private static decimal Money(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);
}
