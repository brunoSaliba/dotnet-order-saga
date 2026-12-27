using Microsoft.Extensions.Options;

namespace OrderSaga.FakeGateway.Charging;

/// <summary>Lentidão e erro simulados. Age depois do endpoint, quando a cobrança ou a anulação já está gravada.</summary>
public sealed class SimulatedFailures(IOptions<GatewayOptions> options) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        await Task.Delay(options.Value.Latency, context.HttpContext.RequestAborted);

#pragma warning disable CA5394 // Sorteia uma falha simulada; não protege nada.
        var fails = Random.Shared.NextDouble() < options.Value.ErrorRate;
#pragma warning restore CA5394

        return fails ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : result;
    }
}
