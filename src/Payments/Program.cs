using OrderSaga.Contracts;
using OrderSaga.Payments;
using OrderSaga.Payments.Charging;
using OrderSaga.ServiceDefaults;
using Wolverine.ErrorHandling;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("payments");
builder.Services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.Section)
    .Validate(options => options.IsValid(), "Gateway:Url deve ser um endereço http ou https.")
    .ValidateOnStart();
builder.Services.AddSingleton<GatewayClient>();
builder.AddServiceMessaging<PaymentsDbContext>(Topology.Payments, options =>
{
    options.Send<PaymentApproved>(from: Topology.Payments, to: Topology.PaymentEvents);
    options.Send<PaymentDeclined>(from: Topology.Payments, to: Topology.PaymentEvents);
    options.Send<PaymentCancelled>(from: Topology.Payments, to: Topology.PaymentEvents);

    // Esgotadas as tentativas, a mensagem morre: o prazo do pedido resolve a cobrança, e o lembrete, o cancelamento.
    options.OnException<UnknownGatewayResultException>().ScheduleRetry(
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));
});

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<PaymentsDbContext>(args);
