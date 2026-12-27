namespace OrderSaga.Payments.Charging;

public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>O endereço do gateway. Vem só da configuração: nenhuma mensagem escolhe para onde o Payments liga.</summary>
    public Uri? Url { get; set; }

    /// <summary>Quanto tempo ficar sem chamar o gateway depois de o circuito abrir.</summary>
    public TimeSpan CircuitPause { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>O mínimo de chamadas em 30 segundos para o circuito poder abrir. Com menos, uma falha isolada pesaria demais.</summary>
    public int CircuitMinimumCalls { get; set; } = 10;

    public bool HasValidUrl() => Url is { IsAbsoluteUri: true, Scheme: "http" or "https" };

    public bool HasValidCircuitPause() => CircuitPause >= TimeSpan.FromSeconds(1) && CircuitPause <= TimeSpan.FromMinutes(5);

    public bool HasValidCircuitMinimumCalls() => CircuitMinimumCalls is >= 2 and <= 10_000;
}
