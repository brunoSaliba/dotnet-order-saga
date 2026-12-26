using OrderSaga.Orders;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("orders");
builder.AddServiceMessaging<OrdersDbContext>(Topology.Orders);

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<OrdersDbContext>(args);
