namespace OrderSaga.FakeGateway.Charging;

public enum GatewayMode
{
    Approve,
    Decline,
}

public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>A decisão para chaves novas. As já processadas repetem o resultado gravado.</summary>
    public GatewayMode Mode { get; set; } = GatewayMode.Approve;
}
