using System.Globalization;
using System.Text;
using System.Text.Json;
using OrderSaga.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace OrderSaga.IntegrationTests;

/// <summary>
/// Invariantes S3 e S10: cada caso é uma forma de travar o Orders ou de desviar um comando dele. Quase todos usam os
/// cabeçalhos do Wolverine, que não podem ter efeito quando escritos por quem envia.
/// </summary>
[Collection(nameof(OrderFlowFixture))]
public sealed class BrokerHeaderTests(OrderFlowFixture flow)
{
    [Fact]
    public async Task Request_for_an_acknowledgement_to_a_bad_address_does_not_trap_the_message()
    {
        var id = await SendStockReservedAsync(new() { ["ack-requested"] = "true", ["reply-uri"] = "rabbitmq://nada/x" });

        await flow.Orders.WaitForStatusAsync(id, "AwaitingPayment");
    }

    /// <summary>
    /// Gravada como agendada e com mais de 128 cabeçalhos, a mensagem não poderia mais ser lida, e pararia o agendador:
    /// nenhum prazo venceria. Ela só fica agendada se duas cópias chegarem juntas, então o teste confere o que é gravado.
    /// </summary>
    [Fact]
    public async Task Only_the_trace_is_kept_from_the_sender_headers()
    {
        const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var headers = Enumerable.Range(0, 200).ToDictionary(index => $"extra-{index}", object? (_) => "x");
        headers["time-to-send"] = DateTime.UtcNow.AddHours(1).ToString("o", CultureInfo.InvariantCulture);
        headers["parent-id"] = Trace;

        var message = await flow.SendAsync(
            Topology.Inventory, Topology.StockEvents, "{}"u8.ToArray(), new BasicProperties { Type = typeof(StockReserved).FullName, Headers = headers });

        await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", message), () => "A mensagem inválida não foi guardada como morta.");
        Assert.True(await flow.ScalarAsync<bool>("orders", $"""
            SELECT position('extra-'::bytea IN body) = 0 AND position('time-to-send'::bytea IN body) = 0
              AND position(convert_to({Trace}, 'UTF8') IN body) > 0
            FROM wolverine.wolverine_dead_letters WHERE id = {message}
            """));
    }

    [Fact]
    public async Task Sender_cannot_choose_where_the_next_command_goes()
    {
        var id = await SendStockReservedAsync(new()
        {
            ["reply-requested"] = typeof(ChargePayment).FullName,
            ["reply-uri"] = $"rabbitmq://exchange/{Topology.Orders.Exchange}/routing/{Topology.StockCommands}",
        });
        await flow.Orders.WaitForStatusAsync(id, "AwaitingPayment");

        // O Payments não está em execução: a cobrança fica na fila dele.
        await using var connection = await flow.ConnectToBrokerAsync(Topology.Payments.Name);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: TestContext.Current.CancellationToken);
        await Eventually.TrueAsync(
            async () => await channel.BasicGetAsync(Topology.PaymentCommands, autoAck: true, TestContext.Current.CancellationToken) is { } message
                && JsonElement.Parse(message.Body.Span).GetProperty("orderId").GetGuid() == id,
            () => "A cobrança não chegou à fila do Payments.");
    }

    [Theory]
    [InlineData("OrderSaga.Contracts.StockReserved", "{}")]
    [InlineData("OrderSaga.Contracts.StockReserved", """{"a\u0000b":x}""")]
    [InlineData("a\0b", "{}")]
    public async Task Invalid_message_with_a_null_character_is_still_kept_as_dead(string messageType, string body)
    {
        var message = await flow.SendAsync(Topology.Inventory, Topology.StockEvents, Encoding.UTF8.GetBytes(body), new BasicProperties
        {
            Type = messageType,
            Headers = new Dictionary<string, object?> { ["source"] = "a\0b", ["saga-id"] = "a\0b" },
        });

        await Eventually.TrueAsync(() => flow.IsDeadAsync("orders", message), () => "A mensagem inválida não foi guardada como morta.");
    }

    [Fact]
    public async Task Broker_refuses_a_message_that_is_too_large()
    {
        var error = await Assert.ThrowsAnyAsync<OperationInterruptedException>(() =>
            flow.SendAsync(Topology.Inventory, Topology.StockEvents, new byte[200_000], new BasicProperties()));

        Assert.Equal((ushort)Constants.PreconditionFailed, error.ShutdownReason?.ReplyCode);
    }

    private async Task<Guid> SendStockReservedAsync(Dictionary<string, object?> headers)
    {
        var id = await flow.CreatePendingOrderAsync();
        await flow.SendAsync(
            Topology.Inventory,
            Topology.StockEvents,
            JsonSerializer.SerializeToUtf8Bytes(new StockReserved(id), JsonSerializerOptions.Web),
            new BasicProperties { Type = typeof(StockReserved).FullName, ContentType = "application/json", Headers = headers });

        return id;
    }
}
