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

    internal GatewayProxy Gateway { get; private set; } = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _gateway = await ServiceProcess.StartAsync("FakeGateway", RuntimeSettings("FakeGateway"));
        Gateway = await GatewayProxy.StartAsync(_gateway.Client.BaseAddress!);
        var settings = RuntimeSettings("Payments");
        settings["Gateway:Url"] = Gateway.Url;
        _payments = await ServiceProcess.StartAsync("Payments", settings);
        await CollectAnswersAsync();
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

    public Task WaitForAnswersAsync<TMessage>(Guid orderId, int expected = 1) => Eventually.TrueAsync(
        () => Task.FromResult(AnswersOf<TMessage>(orderId) >= expected),
        () => $"O Payments enviou {AnswersOf<TMessage>(orderId)} de {expected} {typeof(TMessage).Name} do pedido {orderId}.");

    public Task<string> StatusOfAsync(Guid orderId) =>
        ScalarAsync<string>("payments", $"SELECT status FROM payments WHERE order_id = {orderId}");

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
