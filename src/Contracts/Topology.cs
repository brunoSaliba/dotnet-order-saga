namespace OrderSaga.Contracts;

/// <summary>
/// Filas e exchanges do sistema. Cada serviço publica em uma única exchange, que é só dele, e cada fila
/// recebe de um único serviço. As permissões do RabbitMQ dependem desta separação.
/// </summary>
public static class Topology
{
    public const string StockCommands = "inventory.commands";
    public const string PaymentCommands = "payments.commands";

    // Uma fila por remetente: numa fila só, o Orders não saberia se foi mesmo o Payments que aprovou o pagamento.
    public const string StockEvents = "orders.stock-events";
    public const string PaymentEvents = "orders.payment-events";

    public static readonly ServiceTopology Orders = new("orders", Exchange: "orders.commands", Queues: [StockEvents, PaymentEvents]);
    public static readonly ServiceTopology Inventory = new("inventory", Exchange: "inventory.events", Queues: [StockCommands]);
    public static readonly ServiceTopology Payments = new("payments", Exchange: "payments.events", Queues: [PaymentCommands]);

    public static IReadOnlyList<ServiceTopology> Services { get; } = [Orders, Inventory, Payments];

    /// <summary>A chave de roteamento é o nome da fila de destino.</summary>
    public static IReadOnlyList<Route> Routes { get; } =
    [
        new(Orders.Exchange, StockCommands),
        new(Orders.Exchange, PaymentCommands),
        new(Inventory.Exchange, StockEvents),
        new(Payments.Exchange, PaymentEvents),
    ];
}

/// <summary>A exchange em que o serviço publica e as filas que ele lê.</summary>
public sealed record ServiceTopology(string Name, string Exchange, IReadOnlyList<string> Queues);

public sealed record Route(string Exchange, string Queue);
