using OrderSaga.Contracts;
using OrderSaga.Inventory;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("inventory");
builder.AddServiceMessaging<InventoryDbContext>(Topology.Inventory, options =>
{
    options.Send<StockReserved>(from: Topology.Inventory, to: Topology.StockEvents);
    options.Send<StockRejected>(from: Topology.Inventory, to: Topology.StockEvents);
    options.Send<StockReleased>(from: Topology.Inventory, to: Topology.StockEvents);
});

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<InventoryDbContext>(args);
