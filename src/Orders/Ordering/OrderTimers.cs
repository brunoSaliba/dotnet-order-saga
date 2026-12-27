namespace OrderSaga.Orders.Ordering;

// Mensagens que o Orders agenda para si mesmo. Não estão em Contracts porque nunca passam pelo broker.

/// <summary>O pedido demorou demais. Se ainda não terminou, será cancelado.</summary>
public sealed record OrderDeadline(Guid OrderId);

/// <summary>Hora de conferir se o cancelamento terminou e, se não, pedir de novo o que falta.</summary>
public sealed record CancellationReminder(Guid OrderId, int Number);
