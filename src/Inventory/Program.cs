using OrderSaga.Contracts;
using OrderSaga.Inventory;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("inventory");
builder.AddServiceMessaging<InventoryDbContext>(Topology.Inventory, routes =>
{
    routes.Send<StockReserved>(from: Topology.Inventory, to: Topology.Orders);
    routes.Send<StockRejected>(from: Topology.Inventory, to: Topology.Orders);
});

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<InventoryDbContext>(args);
