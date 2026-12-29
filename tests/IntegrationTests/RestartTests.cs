using System.Net;
using System.Net.Sockets;
using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>
/// Uma nova tentativa vence com o Payments parado. Ao voltar, ele precisa cobrar, mesmo se demorar a ter consumidores.
/// Sem o <c>ScheduledMessagesStarter</c>, a mensagem iria para a caixa de saída e nunca sairia de lá.
/// </summary>
public sealed class RestartTests
{
    [Fact]
    public async Task Scheduled_charge_ends_after_a_slow_restart()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        var settings = infrastructure.RuntimeSettings("Payments");
        settings["Gateway:Url"] = $"http://127.0.0.1:{ServiceProcess.FreePort()}";
        var order = Guid.NewGuid();
        await using (await ServiceProcess.StartAsync("Payments", settings))
        {
            await infrastructure.SendAsync(Topology.Orders, Topology.PaymentCommands, new ChargePayment(order, 10m));
            await Eventually.TrueAsync(
                async () => await infrastructure.ScalarAsync<long>("payments", $"SELECT count(*) FROM wolverine.wolverine_incoming_envelopes WHERE status = 'Scheduled'") == 1,
                () => "A nova tentativa não foi agendada.");
        }

        await Eventually.TrueAsync(
            async () => await infrastructure.ScalarAsync<long>("payments", $"SELECT count(*) FROM wolverine.wolverine_incoming_envelopes WHERE execution_time <= now()") == 1,
            () => "A nova tentativa não venceu.");
        await using var gateway = await ServiceProcess.StartAsync("FakeGateway", infrastructure.RuntimeSettings("FakeGateway"));
        settings["Gateway:Url"] = gateway.Client.BaseAddress!.ToString();
        await using var broker = new SlowBrokerProxy(settings["Messaging:Host"], int.Parse(settings["Messaging:Port"], null));
        settings["Messaging:Host"] = IPAddress.Loopback.ToString();
        settings["Messaging:Port"] = $"{broker.Port}";
        await using var payments = await ServiceProcess.StartAsync("Payments", settings);

        var outgoing = 0L;
        await Eventually.TrueAsync(
            async () =>
            {
                outgoing = await infrastructure.ScalarAsync<long>("payments", $"SELECT count(*) FROM wolverine.wolverine_outgoing_envelopes");
                return await infrastructure.ScalarAsync<string>("payments", $"SELECT status FROM payments WHERE order_id = {order}") == "Approved";
            },
            () => $"A cobrança não terminou. Mensagens na caixa de saída: {outgoing}.");
    }

    /// <summary>
    /// Repassa as conexões ao RabbitMQ e segura a segunda. O Wolverine abre primeiro a conexão que recebe e depois a que
    /// envia, e só então cria os consumidores.
    /// </summary>
    private sealed class SlowBrokerProxy : IAsyncDisposable
    {
        // Mais que os 5 segundos em que o Wolverine sorteia a primeira busca, e menos que os 10 do aperto de mão.
        private static readonly TimeSpan Delay = TimeSpan.FromSeconds(7);

        private readonly CancellationTokenSource _stop = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, ServiceProcess.FreePort());
        private readonly Task _loop;

        public SlowBrokerProxy(string host, int port)
        {
            _listener.Start();
            _loop = AcceptAsync(host, port);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task AcceptAsync(string host, int port)
        {
            var connections = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    connections.Add(ForwardAsync(client, host, port, connections.Count == 1 ? Delay : TimeSpan.Zero));
                }
            }
            catch (OperationCanceledException)
            {
                await Task.WhenAll(connections);
            }
        }

        private async Task ForwardAsync(TcpClient client, string host, int port, TimeSpan delay)
        {
            using (client)
            using (var broker = new TcpClient())
            {
                try
                {
                    await Task.Delay(delay, _stop.Token);
                    await broker.ConnectAsync(host, port, _stop.Token);
                    await Task.WhenAny(
                        client.GetStream().CopyToAsync(broker.GetStream(), _stop.Token),
                        broker.GetStream().CopyToAsync(client.GetStream(), _stop.Token));
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or SocketException)
                {
                    // Um dos lados fechou, ou o teste acabou.
                }
            }
        }
    }
}
