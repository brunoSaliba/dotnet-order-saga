namespace OrderSaga.Contracts;

/// <summary>Orders pede ao Payments que cobre o pedido. Como os de estoque, estes contratos só ganham campos opcionais.</summary>
public sealed record ChargePayment(Guid OrderId, decimal Amount);

public sealed record PaymentApproved(Guid OrderId);

public sealed record PaymentDeclined(Guid OrderId);

/// <summary>Orders pede ao Payments que desfaça a cobrança. Vale também se ela ainda não chegou ou foi recusada.</summary>
public sealed record CancelPayment(Guid OrderId);

/// <summary>Nenhum valor do pedido está retido, nem voltará a ser cobrado.</summary>
public sealed record PaymentCancelled(Guid OrderId);
