using OrderSaga.Contracts;
using OrderSaga.Orders;
using OrderSaga.Orders.Api;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("orders");
builder.AddServiceMessaging<OrdersDbContext>(Topology.Orders, routes =>
    routes.Send<ReserveStock>(from: Topology.Orders, to: Topology.Inventory));
builder.AddOrderApi();

var app = builder.Build();
app.MapHealthEndpoints();
app.MapOrderApi();

return await app.RunServiceAsync<OrdersDbContext>(args);
