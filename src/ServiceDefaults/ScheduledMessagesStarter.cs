using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace OrderSaga.ServiceDefaults;

/// <summary>Começa a buscar as mensagens agendadas só depois que os consumidores do serviço existem.</summary>
/// <remarks>
/// O Wolverine 7.4.3 começa antes disso. Se uma mensagem vencida é achada nesse intervalo, ele não vê quem consome a
/// fila e a passa para a caixa de saída, para enviá-la à própria fila. O RabbitMQ não permite esse envio, que se
/// repetiria para sempre.
/// </remarks>
public sealed class ScheduledMessagesStarter(IWolverineRuntime runtime) : IHostedLifecycleService
{
    private IAgent? _polling;

    /// <summary>Desliga a busca que o próprio Wolverine começaria.</summary>
    /// <remarks>
    /// A recuperação das mensagens de processos mortos usa o mesmo valor, somado a um sorteio de até 1 segundo. Por isso
    /// ele não pode ser um prazo longo: se ela começasse antes de <see cref="StartedAsync"/>, esperaria o prazo todo.
    /// </remarks>
    public static void DisableBuiltInPolling(DurabilitySettings durability) =>
        durability.ScheduledJobFirstExecution = Timeout.InfiniteTimeSpan;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var durability = runtime.Options.Durability;
        durability.ScheduledJobFirstExecution = TimeSpan.Zero;
        // As mesmas condições do Wolverine: um comando que só usa a configuração do serviço não tem consumidores.
        if (durability is { Mode: DurabilityMode.Balanced, NodeRole: NodeRole.Serving }
            && durability.Workloads.HasFlag(NodeWorkloads.Messaging))
        {
            _polling = runtime.Storage.StartScheduledJobs(runtime);
        }

        return Task.CompletedTask;
    }

    // Antes de os consumidores pararem.
    public Task StoppingAsync(CancellationToken cancellationToken) =>
        _polling?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
