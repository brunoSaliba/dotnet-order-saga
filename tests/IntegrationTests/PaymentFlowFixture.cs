using System.Collections.Concurrent;
using System.Text.Json;
using OrderSaga.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OrderSaga.IntegrationTests;

/// <summary>
/// Payments e gateway em execução, com o proxy entre eles. O teste faz o papel do Orders: envia os comandos e lê as
/// respostas da fila.
/// </summary>
public sealed class PaymentFlowFixture : InfrastructureFixture
{
    private readonly ConcurrentQueue<(string Type, Guid OrderId)> _answers = new();
    private ServiceProcess? _gateway;
    private ServiceProcess? _payments;
    private IConnection? _connection;

    /// <summary>
    /// O mínimo alto impede o circuito de abrir: ele é um só para o serviço, e um teste com falhas afetaria os outros.
    /// </summary>
    public Dictionary<string, string> CircuitSettings { get; init; } = new() { ["Gateway:CircuitMinimumCalls"] = "10000" };

    public string PaymentsLog => _payments!.Output;

    internal GatewayProxy Gateway { get; private set; } = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _gateway = await ServiceProcess.StartAsync("FakeGateway", RuntimeSettings("FakeGateway"));
        Gateway = await GatewayProxy.StartAsync(_gateway.Client.BaseAddress!);
        var settings = RuntimeSettings("Payments");
        settings["Gateway:Url"] = Gateway.Url;
        foreach (var (key, value) in CircuitSettings)
        {
            settings[key] = value;
        }

        _payments = await ServiceProcess.StartAsync("Payments", settings);
        await CollectAnswersAsync();

        // A primeira cobrança é a mais lenta. Numa máquina ocupada, ela poderia passar do limite das repetições imediatas.
        var id = Guid.NewGuid();
        await ChargeAsync(id, 1m);
        await WaitForAnswersAsync<PaymentApproved>(id);
    }

    public override async ValueTask DisposeAsync()
    {
        await (_connection?.DisposeAsync() ?? default);
        await (_payments?.DisposeAsync() ?? default);
        await (Gateway?.DisposeAsync() ?? default);
        await (_gateway?.DisposeAsync() ?? default);
        await base.DisposeAsync();
    }

    public int AnswersOf<TMessage>(Guid orderId) => _answers.Count(answer => answer == (typeof(TMessage).FullName!, orderId));

    public int AnswersOf(Guid orderId) => _answers.Count(answer => answer.OrderId == orderId);

    public Task<Guid> ChargeAsync(Guid orderId, decimal amount) =>
        SendAsync(Topology.Orders, Topology.PaymentCommands, new ChargePayment(orderId, amount));

    public Task<Guid> CancelAsync(Guid orderId) =>
        SendAsync(Topology.Orders, Topology.PaymentCommands, new CancelPayment(orderId));

    public Task WaitForAnswersAsync<TMessage>(Guid orderId, int expected = 1, TimeSpan? limit = null) => Eventually.TrueAsync(
        () => Task.FromResult(AnswersOf<TMessage>(orderId) >= expected),
        () => $"O Payments enviou {AnswersOf<TMessage>(orderId)} de {expected} {typeof(TMessage).Name} do pedido {orderId}.",
        limit);

    /// <summary>Espera a mensagem falhar e ser agendada, com pelo menos este número de tentativas.</summary>
    public Task WaitUntilScheduledAsync(Guid message, int attempts = 1) => Eventually.TrueAsync(
        () => ScalarAsync<bool>("payments", $"""
            SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_incoming_envelopes
            WHERE id = {message} AND status = 'Scheduled' AND attempts >= {attempts})
            """),
        () => $"A mensagem {message} não foi agendada para uma nova tentativa.");

    /// <summary>Adianta a próxima tentativa de uma mensagem agendada, como se já tivesse havido outras tantas.</summary>
    public Task RetryNowAsync(Guid message, int attempts) => RescheduleAsync(message, attempts, TimeSpan.Zero);

    /// <summary>Adia a próxima tentativa para depois do fim do teste, até <see cref="RetryNowAsync"/>.</summary>
    public Task HoldRetryAsync(Guid message) => RescheduleAsync(message, attempts: 1, TimeSpan.FromHours(1));

    public Task<string> StatusOfAsync(Guid orderId) =>
        ScalarAsync<string>("payments", $"SELECT status FROM payments WHERE order_id = {orderId}");

    private async Task RescheduleAsync(Guid message, int attempts, TimeSpan delay)
    {
        var changed = await ExecuteAsync("payments", $"""
            UPDATE wolverine.wolverine_incoming_envelopes SET attempts = {attempts}, execution_time = now() + {delay}
            WHERE id = {message} AND status = 'Scheduled'
            """);
        Assert.True(changed == 1, $"A mensagem {message} já não estava agendada.");
    }

    private async Task CollectAnswersAsync()
    {
        _connection = await ConnectToBrokerAsync(Topology.Orders.Name);
        var channel = await _connection.CreateChannelAsync();
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) =>
        {
            _answers.Enqueue((message.BasicProperties.Type!, JsonElement.Parse(message.Body.Span).GetProperty("orderId").GetGuid()));
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(Topology.PaymentEvents, autoAck: true, consumer);
    }
}
