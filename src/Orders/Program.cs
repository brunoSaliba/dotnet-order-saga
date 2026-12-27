using OrderSaga.Contracts;
using OrderSaga.Orders;
using OrderSaga.Orders.Api;
using OrderSaga.Orders.Ordering;
using OrderSaga.ServiceDefaults;
using Wolverine;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("orders");
builder.Services.AddOptions<OrderOptions>().BindConfiguration(OrderOptions.Section)
    .Validate(options => options.IsValid(), "Orders:Deadline deve ficar entre 1 segundo e 1 dia.")
    .ValidateOnStart();
builder.AddServiceMessaging<OrdersDbContext>(Topology.Orders, options =>
{
    options.Send<ReserveStock>(from: Topology.Orders, to: Topology.StockCommands);
    options.Send<ReleaseStock>(from: Topology.Orders, to: Topology.StockCommands);
    options.Send<ChargePayment>(from: Topology.Orders, to: Topology.PaymentCommands);
    options.Send<CancelPayment>(from: Topology.Orders, to: Topology.PaymentCommands);

    options.Policies.AddMiddleware(typeof(MessageOrigin));
    // O prazo e o lembrete passam por filas locais. Em memória, uma queda durante o processamento os perderia.
    options.Policies.UseDurableLocalQueues();
});
builder.Services.AddHostedService<OrderMetrics>();
builder.AddOrderApi();

var app = builder.Build();
app.MapHealthEndpoints();
app.MapOrderApi();

return await app.RunServiceAsync<OrdersDbContext>(args);
