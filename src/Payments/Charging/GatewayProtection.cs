using System.Diagnostics;
using Microsoft.Extensions.Options;
using OrderSaga.ServiceDefaults;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace OrderSaga.Payments.Charging;

/// <summary>
/// O que envolve cada chamada ao gateway, de fora para dentro: nova tentativa imediata, circuit breaker e timeout.
/// Cobrança e anulação usam o mesmo circuito, porque o gateway é um só. As tentativas seguintes são agendadas pelo
/// Wolverine.
/// </summary>
public sealed partial class GatewayProtection
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Depois disto, uma falha não é repetida na hora, para não prender o consumidor. O limite só decide se outra
    /// chamada começa. Se cortasse uma em curso, o circuito contaria o corte como sucesso.
    /// </summary>
    private static readonly TimeSpan ImmediateRetryLimit = TimeSpan.FromSeconds(3);

    private static readonly ResiliencePropertyKey<long> StartedAt = new("order-saga.started-at");

    private readonly CircuitBreakerStateProvider _circuit = new();
    private readonly ResiliencePipeline _pipeline;

    public GatewayProtection(IOptions<GatewayOptions> options, ILogger<GatewayProtection> logger)
    {
        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = attempt => ValueTask.FromResult(attempt.Outcome.Exception is HttpRequestException && IsRecent(attempt.Context)),
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromMilliseconds(200),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
            })
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = call => ValueTask.FromResult(call.Outcome.Exception is HttpRequestException or TimeoutRejectedException),
                FailureRatio = 0.5,
                SamplingDuration = TimeSpan.FromSeconds(30),
                MinimumThroughput = options.Value.CircuitMinimumCalls,
                BreakDuration = options.Value.CircuitPause,
                StateProvider = _circuit,
                OnOpened = opened =>
                {
                    LogOpened(logger, opened.BreakDuration.TotalSeconds);
                    return default;
                },
                OnClosed = _ =>
                {
                    LogClosed(logger);
                    return default;
                },
            })
            .AddTimeout(CallTimeout)
            .Build();
        ServiceMeter.Instance.CreateObservableGauge(
            "order_saga.gateway.circuit_open", () => IsCircuitOpen ? 1 : 0, description: "1 com o circuito do gateway aberto");
    }

    /// <summary>Continua verdadeiro depois da pausa, até uma chamada descobrir que o gateway voltou.</summary>
    private bool IsCircuitOpen => _circuit.CircuitState == CircuitState.Open;

    /// <param name="call">
    /// A chamada. Só <see cref="HttpRequestException"/> e timeout contam como falha do gateway. Precisa respeitar o
    /// token que recebe, que é o do timeout.
    /// </param>
    /// <param name="cancellationToken">O desligamento do serviço.</param>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        var context = ResilienceContextPool.Shared.Get(cancellationToken);
        context.Properties.Set(StartedAt, Stopwatch.GetTimestamp());
        try
        {
            return await _pipeline.ExecuteAsync(
                static async (current, call) => await call(current.CancellationToken), context, call);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private static bool IsRecent(ResilienceContext context) =>
        Stopwatch.GetElapsedTime(context.Properties.GetValue(StartedAt, 0)) < ImmediateRetryLimit;

    [LoggerMessage(LogLevel.Warning, "O gateway está falhando. Circuito aberto: nenhuma chamada por {Seconds} segundos.")]
    private static partial void LogOpened(ILogger logger, double seconds);

    [LoggerMessage(LogLevel.Information, "O gateway voltou a responder. Circuito fechado.")]
    private static partial void LogClosed(ILogger logger);
}
