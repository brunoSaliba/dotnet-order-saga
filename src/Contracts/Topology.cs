namespace OrderSaga.Contracts;

/// <summary>
/// Filas e exchanges do sistema. Cada serviço publica em uma única exchange, que é só dele,
/// e lê de uma única fila. As permissões do RabbitMQ dependem desta separação.
/// </summary>
public static class Topology
{
    public static readonly ServiceTopology Orders = new("orders", Exchange: "orders.commands", Queue: "orders.events");
    public static readonly ServiceTopology Inventory = new("inventory", Exchange: "inventory.events", Queue: "inventory.commands");
    public static readonly ServiceTopology Payments = new("payments", Exchange: "payments.events", Queue: "payments.commands");

    public static IReadOnlyList<ServiceTopology> Services { get; } = [Orders, Inventory, Payments];

    /// <summary>A chave de roteamento é o nome da fila de destino.</summary>
    public static IReadOnlyList<Route> Routes { get; } =
    [
        new(Orders.Exchange, Inventory.Queue),
        new(Orders.Exchange, Payments.Queue),
        new(Inventory.Exchange, Orders.Queue),
        new(Payments.Exchange, Orders.Queue),
    ];
}

public sealed record ServiceTopology(string Name, string Exchange, string Queue);

public sealed record Route(string Exchange, string Queue);
