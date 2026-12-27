using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Critérios A3 (cobrança e cancelamento) e A7, invariantes S3, S7, S8 e S9.</summary>
public sealed class PaymentTests(PaymentFlowFixture flow) : IClassFixture<PaymentFlowFixture>
{
    [Fact]
    public async Task Repeated_commands_charge_and_refund_once()
    {
        const int copies = 8;
        var id = Guid.NewGuid();

        await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => flow.ChargeAsync(id, 25.50m)));
        await WaitUntilHandledAsync(id, copies);
        Assert.Equal((25.50m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        await flow.ChargeAsync(id, 25.50m);
        await WaitUntilHandledAsync(id, copies + 1);
        Assert.Equal((25.50m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        await flow.WaitForAnswersAsync<PaymentApproved>(id);

        await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => flow.CancelAsync(id)));
        await flow.WaitForAnswersAsync<PaymentCancelled>(id, copies);
        // Uma cobrança que se atrasou na fila e chega depois do cancelamento.
        await flow.ChargeAsync(id, 25.50m);
        await WaitUntilHandledAsync(id, copies * 2 + 2);

        // Uma cobrança e um estorno.
        Assert.Equal((0m, 2L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        Assert.Equal("Cancelled", await flow.StatusOfAsync(id));
    }

    [Fact]
    public async Task Cancellation_that_arrives_first_prevents_the_charge()
    {
        var id = Guid.NewGuid();

        await flow.CancelAsync(id);
        await flow.WaitForAnswersAsync<PaymentCancelled>(id);
        await flow.ChargeAsync(id, 10m);
        await WaitUntilHandledAsync(id, 2);

        Assert.Equal(0, flow.Gateway.CallsOf(GatewayProxy.Charge, id));
        Assert.Equal(0L, await flow.LedgerEntriesAsync(id));
        Assert.Equal(1, flow.AnswersOf(id));
    }

    [Fact]
    public async Task Cancellation_during_the_charge_refunds_it_and_discards_the_result()
    {
        var id = Guid.NewGuid();
        var release = new TaskCompletionSource();
        flow.Gateway.When(GatewayProxy.Charge, id, async forward =>
        {
            var answer = await forward();
            await release.Task;
            return answer;
        });

        await flow.ChargeAsync(id, 10m);
        await Eventually.TrueAsync(async () => await flow.HeldAmountAsync(id) == 10m, () => "O gateway não cobrou.");
        await flow.CancelAsync(id);
        await flow.WaitForAnswersAsync<PaymentCancelled>(id);
        release.SetResult();
        await WaitUntilHandledAsync(id, 2);

        Assert.Equal((0m, 2L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        Assert.Equal("Cancelled", await flow.StatusOfAsync(id));
        Assert.Equal((0, 1), (flow.AnswersOf<PaymentApproved>(id), flow.AnswersOf(id)));
        Assert.Equal(1, flow.Gateway.CallsOf(GatewayProxy.Charge, id));
    }

    [Fact]
    public async Task Invalid_command_is_kept_as_dead_and_reaches_no_gateway()
    {
        var id = Guid.NewGuid();
        Guid[] invalid =
        [
            await flow.ChargeAsync(id, 0m),
            await flow.ChargeAsync(id, -10m),
            await flow.ChargeAsync(id, 10.001m),
            await flow.ChargeAsync(Guid.Empty, 10m),
            await flow.CancelAsync(Guid.Empty),
        ];

        foreach (var message in invalid)
        {
            await WaitUntilDeadAsync(message);
        }

        Assert.Equal((0, 0), (flow.Gateway.CallsOf(GatewayProxy.Charge, id), flow.Gateway.CallsOf(GatewayProxy.Void, Guid.Empty)));
        Assert.Equal(0L, await flow.ScalarAsync<long>("payments", $"SELECT count(*) FROM payments WHERE order_id IN ({id}, {Guid.Empty})"));
    }

    [Fact]
    public async Task Charge_with_another_amount_is_kept_as_dead()
    {
        var id = Guid.NewGuid();
        await flow.ChargeAsync(id, 10m);
        await flow.WaitForAnswersAsync<PaymentApproved>(id);

        await WaitUntilDeadAsync(await flow.ChargeAsync(id, 1000m));

        Assert.Equal((10m, 1), (await flow.HeldAmountAsync(id), flow.Gateway.CallsOf(GatewayProxy.Charge, id)));
    }

    // Cada pedido recebe uma resposta que não diz o que aconteceu. Todos correm juntos porque a nova tentativa demora.
    [Fact]
    public async Task Unknown_result_decides_nothing_until_the_gateway_answers()
    {
        GatewayBehavior[] unknown =
        [
            _ => throw new IOException("Conexão derrubada."),
            // Cobrou, mas a resposta se perdeu.
            async forward =>
            {
                await forward();
                throw new IOException("Conexão derrubada.");
            },
            // Mais que o limite de espera do Payments, de 5 segundos.
            async forward =>
            {
                await Task.Delay(TimeSpan.FromSeconds(7));
                return await forward();
            },
            _ => Task.FromResult(new GatewayAnswer(500, """{"result":"approved"}""")),
            _ => Task.FromResult(new GatewayAnswer(200, """{"result":"talvez"}""")),
            _ => Task.FromResult(new GatewayAnswer(200, "<html>")),
            _ => Task.FromResult(new GatewayAnswer(200, "null")),
            // Um resultado conhecido, mas da outra operação.
            _ => Task.FromResult(new GatewayAnswer(200, """{"result":"voided"}""")),
        ];

        await Task.WhenAll(unknown.Select(async behavior =>
        {
            var id = Guid.NewGuid();
            await AssertUndecidedAsync(id, GatewayProxy.Charge, behavior, "Pending", () => flow.ChargeAsync(id, 10m));
            await flow.WaitForAnswersAsync<PaymentApproved>(id);
            Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        }).Concat(unknown.SkipLast(1).Append(_ => Task.FromResult(new GatewayAnswer(200, """{"result":"approved"}"""))).Select(async behavior =>
        {
            var id = Guid.NewGuid();
            await flow.ChargeAsync(id, 10m);
            await flow.WaitForAnswersAsync<PaymentApproved>(id);
            await AssertUndecidedAsync(id, GatewayProxy.Void, behavior, "Cancelling", () => flow.CancelAsync(id));
            await flow.WaitForAnswersAsync<PaymentCancelled>(id);
            Assert.Equal((0m, 2L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        })));
    }

    /// <summary>Envia o comando, confere que o status não decidiu nada e devolve o gateway ao normal.</summary>
    private async Task AssertUndecidedAsync(
        Guid id, string operation, GatewayBehavior behavior, string status, Func<Task<Guid>> send)
    {
        var answers = flow.AnswersOf(id);
        flow.Gateway.When(operation, id, behavior);

        var message = await send();
        await Eventually.TrueAsync(
            () => flow.ScalarAsync<bool>("payments", $"SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_incoming_envelopes WHERE id = {message} AND status = 'Scheduled')"),
            () => $"O comando {operation} do pedido {id} não foi agendado para nova tentativa.");
        flow.Gateway.Reset(operation, id);

        Assert.Equal(status, await flow.StatusOfAsync(id));
        Assert.Equal(answers, flow.AnswersOf(id));
    }

    private Task WaitUntilHandledAsync(Guid orderId, long expected) => Eventually.TrueAsync(
        async () => await flow.HandledAsync("payments", orderId) == expected,
        () => $"O Payments não processou {expected} mensagens do pedido {orderId}.");

    private Task WaitUntilDeadAsync(Guid message) =>
        Eventually.TrueAsync(() => flow.IsDeadAsync("payments", message), () => $"A mensagem {message} não foi guardada como morta.");
}
