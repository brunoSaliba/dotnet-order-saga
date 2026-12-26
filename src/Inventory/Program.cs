using OrderSaga.Inventory;
using OrderSaga.Contracts;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("inventory");
builder.AddServiceMessaging<InventoryDbContext>(Topology.Inventory);

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<InventoryDbContext>(args);
