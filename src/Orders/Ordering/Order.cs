namespace OrderSaga.Orders.Ordering;

public enum OrderStatus
{
    /// <summary>Aceito; esperando a resposta do estoque.</summary>
    Pending,

    /// <summary>Estoque reservado; esperando o pagamento.</summary>
    AwaitingPayment,

    /// <summary>Desfazendo a reserva e, se preciso, a cobrança; esperando as confirmações.</summary>
    Cancelling,

    /// <summary>Encerrado com a venda paga.</summary>
    Confirmed,

    /// <summary>Encerrado sem venda, com o estoque devolvido e nenhum valor retido.</summary>
    Cancelled,
}

/// <summary>
/// O pedido que o cliente consulta. Fica separado da saga porque o Wolverine apaga a saga concluída, e o
/// pedido precisa continuar disponível com o seu histórico.
/// </summary>
public sealed class Order
{
    private readonly List<OrderItem> _items = [];
    private readonly List<TimelineEntry> _timeline = [];

    private Order()
    {
    }

    public Guid Id { get; private set; }

    public OrderStatus Status { get; private set; }

    public decimal Total { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Repete a última data da linha do tempo, para as métricas acharem o pedido mais parado com um índice.</summary>
    public DateTimeOffset StatusChangedAt { get; private set; }

    public IReadOnlyList<OrderItem> Items => _items;

    public IReadOnlyList<TimelineEntry> Timeline => _timeline;

    public static Order Place(IEnumerable<OrderItem> items, DateTimeOffset now)
    {
        var order = new Order { Id = Guid.CreateVersion7(now), CreatedAt = now };
        order._items.AddRange(items);
        order.Total = order._items.Sum(item => item.UnitPrice * item.Quantity);
        order.MoveTo(OrderStatus.Pending, now);

        return order;
    }

    /// <summary>Muda o status e registra a mudança na linha do tempo. Quem decide a mudança é a saga.</summary>
    public void MoveTo(OrderStatus status, DateTimeOffset now)
    {
        Status = status;
        StatusChangedAt = now;
        _timeline.Add(new TimelineEntry(status, now));
    }
}

/// <summary>Um item com o preço do momento da compra: uma mudança no catálogo não altera pedidos antigos.</summary>
public sealed class OrderItem(string sku, int quantity, decimal unitPrice)
{
    public long Id { get; private set; }

    public string Sku { get; private set; } = sku;

    public int Quantity { get; private set; } = quantity;

    public decimal UnitPrice { get; private set; } = unitPrice;
}

public sealed class TimelineEntry(OrderStatus status, DateTimeOffset occurredAt)
{
    public long Id { get; private set; }

    public OrderStatus Status { get; private set; } = status;

    public DateTimeOffset OccurredAt { get; private set; } = occurredAt;
}
