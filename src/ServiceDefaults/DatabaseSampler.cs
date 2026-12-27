using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace OrderSaga.ServiceDefaults;

/// <summary>
/// Lê do banco, de tempos em tempos, o que as métricas mostram. Uma contagem feita a cada mudança erraria depois de
/// uma queda ou de uma transação desfeita; a do banco está sempre certa.
/// </summary>
public abstract partial class DatabaseSampler<TContext, TSample>(IServiceScopeFactory scopes, ILogger logger) : BackgroundService
    where TContext : DbContext
    where TSample : class
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private volatile TSample? _latest;

    /// <summary>
    /// A última leitura. Vazia se ela falhou: as métricas publicam então <see cref="double.NaN"/>, que o painel mostra
    /// como falta de dados. Sem publicar nada, o OpenTelemetry continuaria enviando o último número.
    /// </summary>
    protected TSample? Latest => _latest;

    protected abstract Task<TSample> ReadAsync(TContext db, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                _latest = await SampleAsync(stoppingToken);
            }
            // Uma exceção que saísse daqui encerraria o serviço por causa de uma métrica.
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                _latest = null;
                LogFailed(logger, error);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task<TSample> SampleAsync(CancellationToken cancellationToken)
    {
        // Sem isto, cada leitura viraria um trace.
        using var noTraces = SuppressInstrumentationScope.Begin();
        await using var scope = scopes.CreateAsyncScope();

        return await ReadAsync(scope.ServiceProvider.GetRequiredService<TContext>(), cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning, "Não foi possível ler as métricas do banco. Elas ficam sem valor até a próxima leitura.")]
    private static partial void LogFailed(ILogger logger, Exception error);
}
