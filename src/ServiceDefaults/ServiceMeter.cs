using System.Diagnostics.Metrics;

namespace OrderSaga.ServiceDefaults;

/// <summary>Onde os serviços registram as próprias métricas. Nenhuma leva id de pedido, que criaria uma série por pedido.</summary>
public static class ServiceMeter
{
    public const string Name = "OrderSaga";

    public static readonly Meter Instance = new(Name);
}
