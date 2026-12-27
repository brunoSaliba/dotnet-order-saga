namespace OrderSaga.Contracts;

/// <summary>
/// Orders pede ao Inventory que reserve todos os itens, ou nenhum. Os contratos deste arquivo só ganham
/// campos opcionais: uma mensagem antiga pode estar na fila durante a troca de versão.
/// </summary>
public sealed record ReserveStock(Guid OrderId, IReadOnlyList<StockRequest> Items);

public sealed record StockRequest(string Sku, int Quantity);

/// <summary>Todos os itens do pedido foram reservados.</summary>
public sealed record StockReserved(Guid OrderId);

/// <summary>Faltou saldo de pelo menos um item, e nada foi reservado.</summary>
public sealed record StockRejected(Guid OrderId);

/// <summary>Orders pede ao Inventory que desfaça a reserva. Vale também se ela ainda não chegou ou foi recusada.</summary>
public sealed record ReleaseStock(Guid OrderId);

/// <summary>Nada do pedido está reservado, nem voltará a ser.</summary>
public sealed record StockReleased(Guid OrderId);
