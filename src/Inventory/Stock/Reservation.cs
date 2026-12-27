using OrderSaga.Contracts;

namespace OrderSaga.Inventory.Stock;

public enum ReservationStatus
{
    Reserved,
    Rejected,

    /// <summary>Devolvida, ou cancelada antes de chegar. O pedido não pode mais reservar.</summary>
    Released,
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

    /// <summary>
    /// Os itens baixados do estoque. Continuam aqui depois da devolução, como registro. Vazio quando a reserva
    /// foi recusada ou nem chegou a acontecer.
    /// </summary>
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

    /// <summary>Devolve os itens, uma única vez. O estoque recebido precisa estar travado.</summary>
    public void Release(IReadOnlyDictionary<string, StockItem> stock)
    {
        if (Status != ReservationStatus.Reserved)
        {
            throw new InvalidOperationException($"Reserva {OrderId} em {Status} não tem itens a devolver.");
        }

        foreach (var item in _items)
        {
            stock[item.Sku].Return(item.Quantity);
        }

        Status = ReservationStatus.Released;
    }

    /// <summary>A resposta a um pedido de reserva. A mesma decisão gera sempre a mesma resposta.</summary>
    public object ToReply() => Status switch
    {
        ReservationStatus.Reserved => new StockReserved(OrderId),
        ReservationStatus.Rejected or ReservationStatus.Released => new StockRejected(OrderId),
        _ => throw new InvalidOperationException($"Reserva {OrderId} com status desconhecido: {Status}."),
    };
}

public sealed class ReservationItem(string sku, int quantity)
{
    public long Id { get; private set; }

    public string Sku { get; private set; } = sku;

    public int Quantity { get; private set; } = quantity;
}
