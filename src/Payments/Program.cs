using OrderSaga.Contracts;
using OrderSaga.Payments;
using OrderSaga.Payments.Charging;
using OrderSaga.ServiceDefaults;
using Wolverine.ErrorHandling;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("payments");
builder.Services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.Section)
    .Validate(options => options.HasValidUrl(), "Gateway:Url deve ser um endereço http ou https.")
    .Validate(options => options.HasValidCircuitPause(), "Gateway:CircuitPause deve ficar entre 00:00:01 e 00:05:00.")
    .Validate(options => options.HasValidCircuitMinimumCalls(), "Gateway:CircuitMinimumCalls deve ficar entre 2 e 10000.")
    .ValidateOnStart();
builder.Services.AddSingleton<GatewayProtection>();
builder.Services.AddSingleton<GatewayClient>();
builder.AddServiceMessaging<PaymentsDbContext>(Topology.Payments, options =>
{
    options.Send<PaymentApproved>(from: Topology.Payments, to: Topology.PaymentEvents);
    options.Send<PaymentDeclined>(from: Topology.Payments, to: Topology.PaymentEvents);
    options.Send<PaymentCancelled>(from: Topology.Payments, to: Topology.PaymentEvents);

    // Vale para CancelPayment: a cobrança tem a própria regra. Se as tentativas acabarem, a mensagem morre, e o lembrete
    // da saga envia outra. A variação evita que os pedidos parados durante uma queda voltem todos no mesmo instante.
    options.OnException<UnknownGatewayResultException>()
        .ScheduleRetry(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2))
        .WithBoundedJitter(0.25);
});

var app = builder.Build();
app.MapHealthEndpoints();
// Sem isto, o painel só mostraria o estado do circuito depois da primeira cobrança.
app.Lifetime.ApplicationStarted.Register(() => app.Services.GetRequiredService<GatewayProtection>());

return await app.RunServiceAsync<PaymentsDbContext>(args);
