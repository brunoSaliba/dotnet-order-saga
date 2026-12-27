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
