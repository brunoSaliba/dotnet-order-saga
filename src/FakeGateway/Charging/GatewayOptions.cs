namespace OrderSaga.FakeGateway.Charging;

public enum GatewayMode
{
    Approve,
    Decline,
}

/// <summary>Como o gateway se comporta. Só a configuração muda isto: nenhum endpoint o faz em execução.</summary>
public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>A decisão para chaves novas. As já processadas repetem o resultado gravado.</summary>
    public GatewayMode Mode { get; set; } = GatewayMode.Approve;

    /// <summary>Quanto esperar antes de responder, com o resultado já gravado.</summary>
    public TimeSpan Latency { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// A fração das chamadas, de 0 a 1, que responde 503 depois de gravar. É a pior falha para quem chama: o valor foi
    /// cobrado, e a resposta não diz.
    /// </summary>
    public double ErrorRate { get; set; }

    public bool HasValidLatency() => Latency >= TimeSpan.Zero && Latency <= TimeSpan.FromMinutes(1);

    public bool HasValidErrorRate() => ErrorRate is >= 0 and <= 1;
}
