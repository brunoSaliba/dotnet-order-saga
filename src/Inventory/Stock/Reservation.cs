using OrderSaga.Contracts;

namespace OrderSaga.Inventory.Stock;

public enum ReservationStatus
{
    Reserved,
    Rejected,
}

/// <summary>
/// O que foi decidido para um pedido. A linha nunca é apagada: é ela que impede um comando repetido de
/// reservar de novo, mesmo que chegue dias depois e com outro id de mensagem.
/// </summary>
public sealed class Reservation
{
    private readonly List<ReservationItem> _items = [];

    private Reservation()
    {
    }

    public Guid OrderId { get; private set; }

    public ReservationStatus Status { get; private set; }

    /// <summary>Os itens baixados do estoque. Vazio quando a reserva foi recusada.</summary>
    public IReadOnlyList<ReservationItem> Items => _items;

    /// <summary>Baixa todos os itens, ou nenhum. O estoque recebido precisa estar travado.</summary>
    public void Decide(IReadOnlyList<StockRequest> requests, IReadOnlyDictionary<string, StockItem> stock)
    {
        var available = requests.All(request => stock.TryGetValue(request.Sku, out var item) && item.Has(request.Quantity));
        if (!available)
        {
            Status = ReservationStatus.Rejected;
            return;
        }

        foreach (var request in requests)
        {
            stock[request.Sku].Take(request.Quantity);
            _items.Add(new ReservationItem(request.Sku, request.Quantity));
        }

        Status = ReservationStatus.Reserved;
    }

    /// <summary>A mesma decisão gera sempre a mesma resposta.</summary>
    public object ToReply() => Status switch
    {
        ReservationStatus.Reserved => new StockReserved(OrderId),
        ReservationStatus.Rejected => new StockRejected(OrderId),
        _ => throw new InvalidOperationException($"Reserva {OrderId} com status desconhecido: {Status}."),
    };
}

public sealed class ReservationItem(string sku, int quantity)
{
    public long Id { get; private set; }

    public string Sku { get; private set; } = sku;

    public int Quantity { get; private set; } = quantity;
}
