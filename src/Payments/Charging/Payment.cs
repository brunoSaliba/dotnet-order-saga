namespace OrderSaga.Payments.Charging;

public enum PaymentStatus
{
    /// <summary>Cobrança pedida; o resultado ainda não é conhecido.</summary>
    Pending,

    Approved,

    Declined,

    /// <summary>Anulação pedida; ainda não confirmada pelo gateway.</summary>
    Cancelling,

    /// <summary>Nenhum valor retido, e a chave não cobra mais.</summary>
    Cancelled,
}

/// <summary>
/// O pagamento de um pedido. A linha nunca é apagada: é ela que impede um comando repetido ou atrasado de
/// cobrar de novo.
/// </summary>
public sealed class Payment
{
    private Payment()
    {
    }

    public Guid OrderId { get; private set; }

    /// <summary>Vazio quando o cancelamento chegou antes da cobrança.</summary>
    public decimal? Amount { get; private set; }

    public PaymentStatus Status { get; private set; }

    public void MoveTo(PaymentStatus status) => Status = status;
}
