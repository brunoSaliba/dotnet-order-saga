using OrderSaga.Contracts;
using OrderSaga.Orders.Ordering;

namespace OrderSaga.IntegrationTests;

/// <summary>Um ambiente só dos testes de compensação, com o Orders em execução e um prazo curto.</summary>
public sealed class ShortDeadlineFixture : InfrastructureFixture
{
    private ServiceProcess? _orders;

    public HttpClient Orders => _orders!.Client;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var settings = RuntimeSettings("Orders");
        settings["Orders:Deadline"] = "00:00:20";
        _orders = await ServiceProcess.StartAsync("Orders", settings);
    }

    public override async ValueTask DisposeAsync()
    {
        await (_orders?.DisposeAsync() ?? default);
        await base.DisposeAsync();
    }

    internal Task<(ServiceProcess Gateway, ServiceProcess Payments)> StartPaymentsAsync() => StartPaymentsAsync(this, "Approve");

    /// <summary>Inicia o gateway e um Payments ligado a ele.</summary>
    internal static async Task<(ServiceProcess Gateway, ServiceProcess Payments)> StartPaymentsAsync(InfrastructureFixture infrastructure, string mode)
    {
        var gatewaySettings = infrastructure.RuntimeSettings("FakeGateway");
        gatewaySettings["Gateway:Mode"] = mode;
        var gateway = await ServiceProcess.StartAsync("FakeGateway", gatewaySettings);
        var paymentSettings = infrastructure.RuntimeSettings("Payments");
        paymentSettings["Gateway:Url"] = gateway.Client.BaseAddress!.ToString();

        return (gateway, await ServiceProcess.StartAsync("Payments", paymentSettings));
    }
}

/// <summary>Critério A5: sem venda, o estoque volta e nenhum valor fica retido.</summary>
public sealed class CompensationTests(ShortDeadlineFixture flow) : IClassFixture<ShortDeadlineFixture>
{
    [Fact]
    public async Task Deadline_that_keeps_failing_stays_scheduled_until_it_works()
    {
        var order = await PlaceOrderAsync();
        await flow.ExecuteAsync(
            "orders",
            System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                CREATE FUNCTION fail_deadline() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'falha provocada pelo teste'; END $$;
                CREATE TRIGGER fail_deadline BEFORE UPDATE ON orders
                  FOR EACH ROW WHEN (NEW.id = '{{order.Id}}') EXECUTE FUNCTION fail_deadline();
                """),
            role: "owner");

        // Pela regra geral, a mensagem morreria em pouco mais de um segundo, sem nunca ser agendada de novo.
        await Eventually.TrueAsync(
            () => flow.ScalarAsync<bool>("orders", $"""
                SELECT EXISTS (SELECT 1 FROM wolverine.wolverine_incoming_envelopes
                WHERE message_type = {typeof(OrderDeadline).FullName!} AND status = 'Scheduled' AND attempts >= 2
                  AND position(convert_to({order.Id.ToString()}, 'UTF8') IN body) > 0)
                """),
            () => "O prazo não foi agendado de novo depois de falhar duas vezes.",
            TimeSpan.FromMinutes(1));
        await flow.ExecuteAsync("orders", $"DROP TRIGGER fail_deadline ON orders", role: "owner");

        await flow.Orders.WaitForStatusAsync(order.Id, "Cancelling", TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Order_past_the_deadline_without_a_stock_answer_is_cancelled()
    {
        var (gateway, payments) = await flow.StartPaymentsAsync();
        await using var stopGateway = gateway;
        await using var stopPayments = payments;

        var order = await PlaceOrderAsync();
        await flow.Orders.WaitForStatusAsync(order.Id, "Cancelling", TimeSpan.FromMinutes(1));
        // A reserva e a devolução estão na fila, e o Inventory encontra as duas ao voltar.
        await using var inventory = await ServiceProcess.StartAsync("Inventory", flow.RuntimeSettings("Inventory"));

        await AssertCancelledAsync(order, "Pending", "Cancelling", "Cancelled");
    }

    [Fact]
    public async Task Order_past_the_deadline_without_a_payment_answer_is_cancelled()
    {
        await using var inventory = await ServiceProcess.StartAsync("Inventory", flow.RuntimeSettings("Inventory"));

        var order = await PlaceOrderAsync();
        await flow.Orders.WaitForStatusAsync(order.Id, "Cancelling", TimeSpan.FromMinutes(1));
        // A cobrança e o cancelamento estão na fila, e o Payments pode pegar os dois ao mesmo tempo.
        var (gateway, payments) = await flow.StartPaymentsAsync();
        await using var stopGateway = gateway;
        await using var stopPayments = payments;

        await AssertCancelledAsync(order, "Pending", "AwaitingPayment", "Cancelling", "Cancelled");
        await Eventually.TrueAsync(
            async () => await flow.HandledAsync("payments", order.Id) >= 2, () => "O Payments não processou a cobrança e o cancelamento.");
        Assert.Equal(0m, await flow.HeldAmountAsync(order.Id));
    }

    private async Task<(Guid Id, string Sku)> PlaceOrderAsync()
    {
        var sku = await flow.CreateProductAsync(stock: 10);

        return (await (await flow.Orders.PlaceOrderAsync($"teste-{Guid.NewGuid():N}", (sku, 3))).IdAsync(), sku);
    }

    private async Task AssertCancelledAsync((Guid Id, string Sku) order, params string[] timeline)
    {
        var view = await flow.Orders.WaitForStatusAsync(order.Id, "Cancelled", TimeSpan.FromMinutes(1));

        Assert.Equal(timeline, view.GetProperty("timeline").EnumerateArray().Select(entry => entry.GetProperty("status").GetString()));
        Assert.Equal(10, await flow.StockOfAsync(order.Sku));
        Assert.Equal(0m, await flow.HeldAmountAsync(order.Id));
    }
}

/// <summary>Critério A5, com o prazo normal de 5 minutos: dentro do limite de espera do teste, só a recusa pode cancelar.</summary>
public sealed class DeclinedPaymentTests
{
    [Fact]
    public async Task Declined_payment_returns_the_stock()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        var (gateway, payments) = await ShortDeadlineFixture.StartPaymentsAsync(infrastructure, "Decline");
        await using var stopGateway = gateway;
        await using var stopPayments = payments;
        var sku = await infrastructure.CreateProductAsync(stock: 10);

        var id = await (await orders.Client.PlaceOrderAsync("pedido-recusado", (sku, 3))).IdAsync();
        var view = await orders.Client.WaitForStatusAsync(id, "Cancelled", TimeSpan.FromMinutes(1));

        Assert.Equal(
            ["Pending", "AwaitingPayment", "Cancelling", "Cancelled"],
            view.GetProperty("timeline").EnumerateArray().Select(entry => entry.GetProperty("status").GetString()));
        Assert.Equal(10, await infrastructure.StockOfAsync(sku));
        Assert.Equal(0m, await infrastructure.HeldAmountAsync(id));
    }
}

/// <summary>Critério A15: um comando de compensação que morre é enviado de novo pelo lembrete.</summary>
public sealed class LostCompensationTests
{
    [Fact]
    public async Task Release_that_dies_is_sent_again_until_confirmed()
    {
        await using var infrastructure = new InfrastructureFixture();
        await infrastructure.InitializeAsync();
        await using var orders = await ServiceProcess.StartAsync("Orders", infrastructure.RuntimeSettings("Orders"));
        await using var inventory = await ServiceProcess.StartAsync("Inventory", infrastructure.RuntimeSettings("Inventory"));
        var sku = await infrastructure.CreateProductAsync(stock: 10);
        var id = await (await orders.Client.PlaceOrderAsync("pedido-sem-devolucao", (sku, 3))).IdAsync();
        await orders.Client.WaitForStatusAsync(id, "AwaitingPayment");
        await infrastructure.ExecuteAsync(
            "inventory",
            $"""
            CREATE FUNCTION fail_release() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''falha provocada pelo teste''; END';
            CREATE TRIGGER fail_release BEFORE UPDATE ON reservations FOR EACH ROW EXECUTE FUNCTION fail_release();
            """,
            role: "owner");

        await infrastructure.SendAsync(Topology.Payments, Topology.PaymentEvents, new PaymentDeclined(id));
        // O primeiro envio e o do primeiro lembrete, 30 segundos depois, morrem. O segundo lembrete vem 1 minuto depois.
        await Eventually.TrueAsync(
            async () => await infrastructure.ScalarAsync<long>("inventory", $"SELECT count(*) FROM wolverine.wolverine_dead_letters") == 2,
            () => "A devolução não morreu duas vezes.",
            TimeSpan.FromMinutes(1));
        await infrastructure.ExecuteAsync("inventory", $"DROP TRIGGER fail_release ON reservations", role: "owner");

        await orders.Client.WaitForStatusAsync(id, "Cancelled", TimeSpan.FromMinutes(2));
        Assert.Equal(10, await infrastructure.StockOfAsync(sku));
    }
}
