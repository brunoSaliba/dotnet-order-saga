using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace OrderSaga.ServiceDefaults;

public static class HealthEndpoints
{
    internal const string ReadyTag = "ready";

    /// <summary>
    /// <c>/health/live</c> diz se o processo responde. <c>/health/ready</c> diz se o banco responde.
    /// O broker fica fora de propósito: se ele cair, o outbox guarda as mensagens e o serviço segue útil.
    /// </summary>
    public static WebApplication MapHealthEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) });

        return app;
    }
}
