namespace OrderSaga.FakeGateway.Charging;

public enum ChargeStatus
{
    Approved,
    Declined,

    /// <summary>Anulada, com ou sem cobrança antes. É definitivo: a chave não cobra mais.</summary>
    Voided,
}

/// <summary>O que aconteceu com uma chave de idempotência. A linha nunca é apagada.</summary>
public sealed class Charge
{
    private Charge()
    {
    }

    public Guid Key { get; private set; }

    /// <summary>Vazio quando a anulação chegou antes de qualquer cobrança.</summary>
    public decimal? Amount { get; private set; }

    public ChargeStatus Status { get; private set; }

    /// <summary>Bloqueia a chave e, se houve cobrança, devolve o lançamento que a estorna.</summary>
    public LedgerEntry? Void()
    {
        var refund = Status == ChargeStatus.Approved ? new LedgerEntry(Key, LedgerEntryType.Refund, -Amount!.Value) : null;
        Status = ChargeStatus.Voided;

        return refund;
    }
}

public enum LedgerEntryType
{
    Charge,
    Refund,
}

/// <summary>Dinheiro que entrou (positivo) ou saiu (negativo). A soma de uma chave é o valor retido.</summary>
public sealed class LedgerEntry(Guid chargeKey, LedgerEntryType type, decimal amount)
{
    public long Id { get; private set; }

    public Guid ChargeKey { get; private set; } = chargeKey;

    public LedgerEntryType Type { get; private set; } = type;

    public decimal Amount { get; private set; } = amount;
}
