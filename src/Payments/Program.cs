using OrderSaga.Payments;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("payments");
builder.AddServiceMessaging<PaymentsDbContext>(Topology.Payments);

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<PaymentsDbContext>(args);
