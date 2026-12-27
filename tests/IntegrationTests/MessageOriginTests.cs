using System.Globalization;
using System.Text.Json;
using OrderSaga.Contracts;
using OrderSaga.Orders.Ordering;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Serialization;

namespace OrderSaga.IntegrationTests;

/// <summary>Invariante S10: um serviço não responde no lugar de outro, nem com a mensagem reprocessada.</summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class MessageOriginTests(OrderFlowFixture flow)
{
    [Fact]
    public async Task Message_from_the_wrong_sender_is_kept_as_dead_and_changes_nothing()
    {
        var id = await PlaceOrderAwaitingPaymentAsync();
        var approved = JsonSerializer.SerializeToUtf8Bytes(new PaymentApproved(id), JsonSerializerOptions.Web);

        Guid[] forged =
        [
            await flow.SendAsync(Topology.Inventory, Topology.StockEvents, new PaymentApproved(id)),
            await flow.SendAsync(Topology.Payments, Topology.PaymentEvents, new StockReleased(id)),
            // Mensagens que o Orders só envia para si mesmo.
            await flow.SendAsync(Topology.Inventory, Topology.StockEvents, new OrderDeadline(id)),
            await flow.SendAsync(Topology.Inventory, Topology.StockEvents, new CancellationReminder(id, 1)),
            // Com cabeçalhos do Wolverine que dizem outra fila e pedem a execução daqui a pouco.
            await flow.SendAsync(Topology.Inventory, Topology.StockEvents, approved, new BasicProperties
            {
                Type = typeof(PaymentApproved).FullName,
                ContentType = "application/json",
                Headers = new Dictionary<string, object?>
                {
                    ["destination"] = $"rabbitmq://queue/{Topology.PaymentEvents}",
                    ["time-to-send"] = DateTime.UtcNow.AddSeconds(2).ToString("yyyy-MM-dd HH:mm:ss:ffffff Z", CultureInfo.InvariantCulture),
                },
            }),
        ];

        foreach (var message in forged)
        {
            await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", message), () => $"A mensagem {Array.IndexOf(forged, message)} não foi recusada.");
        }

        Assert.Equal("AwaitingPayment", await StatusOfAsync(id));
    }

    // O tipo interno do Wolverine que reenvia o próprio conteúdo ao destino escrito nele, pelos seus dois nomes.
    [Theory]
    [InlineData("scheduled-envelope")]
    [InlineData("envelope")]
    public async Task Message_inside_a_message_is_not_forwarded(string messageType)
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var command = new ReserveStock(await flow.CreatePendingOrderAsync(), [new StockRequest(sku, 1)]);
        var hidden = new Envelope
        {
            Id = Guid.NewGuid(),
            MessageType = typeof(ReserveStock).FullName,
            ContentType = "application/json",
            Data = JsonSerializer.SerializeToUtf8Bytes(command, JsonSerializerOptions.Web),
            Destination = RabbitMqEndpointUri.Routing(Topology.Orders.Exchange, Topology.StockCommands),
        };

        var id = await flow.SendAsync(
            Topology.Inventory,
            Topology.StockEvents,
            EnvelopeSerializer.Serialize(hidden),
            new BasicProperties { Type = messageType, ContentType = "binary/envelope" });

        await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", id), () => "O Orders abriu uma mensagem dentro de outra.");
        Assert.Equal(0L, await flow.ReceivedAsync<ReserveStock>("inventory", command.OrderId));
        Assert.Equal(10, await flow.StockOfAsync(sku));
    }

    [Fact]
    public async Task Legitimate_answer_is_still_accepted_after_a_scheduled_retry()
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var command = new ReserveStock(await flow.CreatePendingOrderAsync(), [new StockRequest(sku, 1)]);
        // Uma falha temporária do banco: a mensagem é gravada como agendada e volta depois.
        await flow.ExecuteAsync(
            "orders",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION origin_fail() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'falha provocada pelo teste' USING ERRCODE = 'too_many_connections'; END $$;
                CREATE TRIGGER origin_fail BEFORE UPDATE ON orders
                  FOR EACH ROW WHEN (NEW.id = '{{command.OrderId}}') EXECUTE FUNCTION origin_fail();
                """),
            role: "owner");

        await flow.SendToInventoryAsync(command);

        // Pela regra geral, a mensagem morreria em pouco mais de um segundo, sem nunca ser agendada.
        await Eventually.TrueAsync(
            () => flow.ScalarAsync<bool>("orders", $"""
                SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_incoming_envelopes
                WHERE message_type = {typeof(StockReserved).FullName!} AND status = 'Scheduled'
                  AND position(convert_to({command.OrderId.ToString()}, 'UTF8') IN body) > 0)
                """),
            () => "A resposta não foi agendada para uma nova tentativa.");
        await flow.ExecuteAsync("orders", $"DROP TRIGGER origin_fail ON orders", role: "owner");

        await flow.Orders.WaitForStatusAsync(command.OrderId, "AwaitingPayment", TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Replayed_message_from_the_wrong_sender_dies_again()
    {
        var id = await PlaceOrderAwaitingPaymentAsync();
        var forged = await flow.SendAsync(Topology.Inventory, Topology.StockEvents, new PaymentApproved(id));
        await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", forged), () => "A mensagem forjada não foi recusada.");

        await flow.ReplayAsync("Orders", forged);

        // Sem conferir o número de reprocessamentos, o teste passaria mesmo que nada tivesse sido reprocessado.
        await Eventually.TrueAsync(
            () => flow.ScalarAsync<bool>("orders", $"SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_dead_letters WHERE id = {forged} AND replay_count = 1)"),
            () => "A mensagem forjada não voltou para as mortas.");
        Assert.Equal("AwaitingPayment", await StatusOfAsync(id));
    }

    private async Task<Guid> PlaceOrderAwaitingPaymentAsync()
    {
        var sku = await flow.CreateProductAsync(stock: 10);
        var id = await (await flow.Orders.PlaceOrderAsync($"teste-{Guid.NewGuid():N}", (sku, 1))).IdAsync();
        await flow.Orders.WaitForStatusAsync(id, "AwaitingPayment");

        return id;
    }

    private Task<string> StatusOfAsync(Guid id) => flow.ScalarAsync<string>("orders", $"SELECT status FROM orders WHERE id = {id}");
}
