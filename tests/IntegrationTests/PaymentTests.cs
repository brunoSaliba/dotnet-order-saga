using OrderSaga.Contracts;

namespace OrderSaga.IntegrationTests;

/// <summary>Critérios A3 (cobrança e cancelamento), A7 e A16 (novas tentativas), invariantes S3, S7, S8 e S9.</summary>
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
        await Task.WhenAll(UnknownAnswers("approved", ofTheOtherOperation: "voided").Select(async unknown =>
        {
            var id = Guid.NewGuid();
            await AssertUndecidedAsync(id, GatewayProxy.Charge, unknown, "Pending", () => flow.ChargeAsync(id, 10m));
            await flow.WaitForAnswersAsync<PaymentApproved>(id);
            Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        }).Concat(UnknownAnswers("voided", ofTheOtherOperation: "approved").Select(async unknown =>
        {
            var id = Guid.NewGuid();
            await flow.ChargeAsync(id, 10m);
            await flow.WaitForAnswersAsync<PaymentApproved>(id);
            await AssertUndecidedAsync(id, GatewayProxy.Void, unknown, "Cancelling", () => flow.CancelAsync(id));
            await flow.WaitForAnswersAsync<PaymentCancelled>(id);
            Assert.Equal((0m, 2L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        })));
    }

    [Fact]
    public async Task Single_network_failure_is_retried_at_once()
    {
        var id = Guid.NewGuid();
        flow.Gateway.When(GatewayProxy.Charge, id, async forward =>
        {
            flow.Gateway.Reset(GatewayProxy.Charge, id);
            await forward();
            throw new IOException("Conexão derrubada.");
        });

        var message = await flow.ChargeAsync(id, 10m);
        await flow.WaitForAnswersAsync<PaymentApproved>(id);
        await WaitUntilHandledAsync(id, 1);

        Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        Assert.Equal(2, flow.Gateway.CallsOf(GatewayProxy.Charge, id));
        // Uma mensagem agendada voltaria com mais de uma tentativa.
        Assert.True(await flow.ScalarAsync<int>(
            "payments", $"SELECT attempts FROM wolverine.wolverine_incoming_envelopes WHERE id = {message}") <= 1);
    }

    // O Wolverine conta as tentativas da mensagem, e não as de cada erro. Pela regra geral, que tem 5, esta morreria.
    [Fact]
    public async Task Old_charge_survives_a_temporary_database_failure()
    {
        var id = Guid.NewGuid();
        flow.Gateway.When(GatewayProxy.Charge, id, _ => throw new IOException("Conexão derrubada."));
        var message = await flow.ChargeAsync(id, 10m);
        await flow.WaitUntilScheduledAsync(message);
        await flow.ExecuteAsync(
            "payments",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION fail_result() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'falha provocada pelo teste' USING ERRCODE = 'too_many_connections'; END $$;
                CREATE TRIGGER fail_result BEFORE UPDATE ON payments
                  FOR EACH ROW WHEN (NEW.order_id = '{{id}}') EXECUTE FUNCTION fail_result();
                """),
            role: "owner");
        flow.Gateway.Reset(GatewayProxy.Charge, id);

        await flow.RetryNowAsync(message, attempts: 10);
        await flow.WaitUntilScheduledAsync(message, attempts: 11);
        Assert.Equal(("Pending", 10m), (await flow.StatusOfAsync(id), await flow.HeldAmountAsync(id)));

        await flow.ExecuteAsync("payments", $"DROP TRIGGER fail_result ON payments", role: "owner");
        await flow.RetryNowAsync(message, attempts: 11);
        await flow.WaitForAnswersAsync<PaymentApproved>(id);
        Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
    }

    [Fact]
    public async Task Replayed_charge_does_not_charge_again()
    {
        var id = Guid.NewGuid();
        // Falha ao gravar o resultado, com o valor já cobrado.
        await flow.ExecuteAsync(
            "payments",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION kill_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'falha provocada pelo teste'; END $$;
                CREATE TRIGGER kill_result BEFORE UPDATE ON payments
                  FOR EACH ROW WHEN (NEW.order_id = '{{id}}') EXECUTE FUNCTION kill_result();
                """),
            role: "owner");
        var message = await flow.ChargeAsync(id, 10m);
        await WaitUntilDeadAsync(message);
        Assert.Equal((10m, 0), (await flow.HeldAmountAsync(id), flow.AnswersOf(id)));
        await flow.ExecuteAsync("payments", $"DROP TRIGGER kill_result ON payments", role: "owner");

        await flow.ReplayAsync("Payments", message);

        await flow.WaitForAnswersAsync<PaymentApproved>(id);
        Assert.Equal((10m, 1L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
    }

    [Fact]
    public async Task Cancellation_stops_a_charge_that_is_still_being_retried()
    {
        var id = Guid.NewGuid();
        // Cobra, mas a resposta nunca chega.
        flow.Gateway.When(GatewayProxy.Charge, id, async forward =>
        {
            await forward();
            throw new IOException("Conexão derrubada.");
        });
        var charge = await flow.ChargeAsync(id, 10m);
        await flow.WaitUntilScheduledAsync(charge);
        await flow.HoldRetryAsync(charge);
        var calls = flow.Gateway.CallsOf(GatewayProxy.Charge, id);

        await flow.CancelAsync(id);
        await flow.WaitForAnswersAsync<PaymentCancelled>(id);
        await flow.RetryNowAsync(charge, attempts: 1);
        await WaitUntilHandledAsync(id, 2);

        Assert.Equal((0m, 2L), (await flow.HeldAmountAsync(id), await flow.LedgerEntriesAsync(id)));
        Assert.Equal(1, flow.AnswersOf(id));
        Assert.Equal(calls, flow.Gateway.CallsOf(GatewayProxy.Charge, id));
    }

    /// <summary>
    /// Respostas que não dizem o que aconteceu, e quantas chamadas cada uma causa antes de a mensagem ser agendada:
    /// 3 quando a falha é repetida na hora, 1 quando não é.
    /// </summary>
    /// <param name="result">O resultado que decidiria a operação, se a resposta fosse aceita.</param>
    /// <param name="ofTheOtherOperation">Um resultado conhecido, mas que não vale para esta operação.</param>
    private static (GatewayBehavior Behavior, int Calls)[] UnknownAnswers(string result, string ofTheOtherOperation)
    {
        var decided = $$"""{"result":"{{result}}"}""";
        var tooLarge = $$"""{"result":"{{result}}","padding":"{{new string('x', 17 * 1024)}}"}""";

        return
        [
            (_ => throw new IOException("Conexão derrubada."), 3),
            // Fez o que foi pedido, mas a resposta se perdeu.
            (async forward =>
            {
                await forward();
                throw new IOException("Conexão derrubada.");
            }, 3),
            // Mais que o limite de espera do Payments, de 5 segundos.
            (async forward =>
            {
                await Task.Delay(TimeSpan.FromSeconds(7));
                return await forward();
            }, 1),
            (_ => Task.FromResult(new GatewayAnswer(500, decided)), 3),
            (_ => Task.FromResult(new GatewayAnswer(200, tooLarge)), 3),
            (_ => Task.FromResult(new GatewayAnswer(302, decided, Location: $"/redirected/{result}")), 1),
            (_ => Task.FromResult(new GatewayAnswer(404, decided)), 1),
            (_ => Task.FromResult(new GatewayAnswer(200, """{"result":"talvez"}""")), 1),
            (_ => Task.FromResult(new GatewayAnswer(200, "<html>")), 1),
            (_ => Task.FromResult(new GatewayAnswer(200, "null")), 1),
            (_ => Task.FromResult(new GatewayAnswer(200, $$"""{"result":"{{ofTheOtherOperation}}"}""")), 1),
        ];
    }

    /// <summary>Envia o comando, confere que o status não decidiu nada e devolve o gateway ao normal.</summary>
    private async Task AssertUndecidedAsync(
        Guid id, string operation, (GatewayBehavior Behavior, int Calls) unknown, string status, Func<Task<Guid>> send)
    {
        var answers = flow.AnswersOf(id);
        flow.Gateway.When(operation, id, unknown.Behavior);

        var message = await send();
        await flow.WaitUntilScheduledAsync(message);
        var calls = flow.Gateway.CallsOf(operation, id);
        flow.Gateway.Reset(operation, id);

        Assert.Equal(unknown.Calls, calls);
        Assert.Equal(status, await flow.StatusOfAsync(id));
        Assert.Equal(answers, flow.AnswersOf(id));
    }

    private Task WaitUntilHandledAsync(Guid orderId, long expected) => Eventually.TrueAsync(
        async () => await flow.HandledAsync("payments", orderId) == expected,
        () => $"O Payments não processou {expected} mensagens do pedido {orderId}.");

    private Task WaitUntilDeadAsync(Guid message) =>
        Eventually.TrueAsync(() => flow.IsDeadAsync("payments", message), () => $"A mensagem {message} não foi guardada como morta.");
}
