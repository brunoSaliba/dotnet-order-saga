using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace OrderSaga.ServiceDefaults;

/// <summary>
/// Encerra o serviço quando a conexão com o RabbitMQ volta enquanto um consumidor estava pausado. Quem o executa o
/// inicia de novo.
/// </summary>
/// <remarks>
/// O Wolverine 7.4.3 pausa o consumidor quando o banco falha e tenta retomá-lo sozinho. Com o RabbitMQ fora, cada
/// tentativa deixa para trás um consumidor que volta com a conexão e pode prender mensagens. Só o fim do processo as
/// devolve à fila. Só a pausa não basta para encerrar: com o RabbitMQ fora, o serviço não conseguiria iniciar.
/// Uma pausa por excesso de mensagens também conta, porque a retomada passa pelo mesmo caminho.
/// </remarks>
public sealed partial class ListenerWatchdog(
    IWolverineRuntime runtime, IHostApplicationLifetime lifetime, ILogger<ListenerWatchdog> logger) : BackgroundService
{
    // O Wolverine espera 2 segundos antes de cada tentativa, então a pausa é vista antes de a primeira falhar.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // O consumidor pode voltar um instante antes de o contador de reconexões subir.
    private static readonly TimeSpan PauseMemory = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IBrokerHealthProbe? broker = null;
        long? pausedAt = null;
        var reconnections = 0;
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // Enquanto inicia, o Wolverine ainda monta a lista de transportes.
            if (!lifetime.ApplicationStarted.IsCancellationRequested)
            {
                continue;
            }

            broker ??= runtime.Options.Transports.OfType<IBrokerHealthProbe>().Single();
            if (runtime.Endpoints.ActiveListeners().Any(listener => listener.Status != ListeningStatus.Accepting))
            {
                pausedAt = Stopwatch.GetTimestamp();
            }

            var latest = (await broker.ProbeAsync(stoppingToken)).ReconnectAttempts;
            if (latest != reconnections && pausedAt is { } moment && Stopwatch.GetElapsedTime(moment) < PauseMemory)
            {
                Shutdown();
                return;
            }

            reconnections = latest;
        }
    }

    private void Shutdown()
    {
        LogShutdown();
        Environment.ExitCode = 1;
        lifetime.StopApplication();
        // O Wolverine não limita o próprio encerramento. Um corte brusco é seguro: o inbox e o outbox guardam tudo.
        _ = Task.Delay(ShutdownLimit).ContinueWith(
            _ => Environment.FailFast("O serviço não terminou a tempo."), TaskScheduler.Default);
    }

    [LoggerMessage(LogLevel.Critical, "O RabbitMQ voltou com um consumidor pausado. Encerrando o serviço para recomeçar limpo.")]
    private partial void LogShutdown();
}
