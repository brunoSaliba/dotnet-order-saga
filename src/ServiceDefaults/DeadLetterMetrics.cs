using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OrderSaga.ServiceDefaults;

public sealed record DeadLetterCount(long Value);

/// <summary>
/// Quantas mensagens mortas o serviço guarda agora. O Wolverine só publica quantas morreram, e esse número não diminui
/// quando elas são reprocessadas.
/// </summary>
public sealed class DeadLetterMetrics<TContext> : DatabaseSampler<TContext, DeadLetterCount>
    where TContext : DbContext
{
    public DeadLetterMetrics(IServiceScopeFactory scopes, ILogger<DeadLetterMetrics<TContext>> logger)
        : base(scopes, logger) =>
        ServiceMeter.Instance.CreateObservableGauge(
            "order_saga.dead_letters", () => Latest?.Value ?? double.NaN, description: "Mensagens mortas guardadas agora");

    protected override async Task<DeadLetterCount> ReadAsync(TContext db, CancellationToken cancellationToken) =>
        new(await db.Database
            .SqlQuery<long>($"""SELECT count(*) AS "Value" FROM wolverine.wolverine_dead_letters""")
            .SingleAsync(cancellationToken));
}
