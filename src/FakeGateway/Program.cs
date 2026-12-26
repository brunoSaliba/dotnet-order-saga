using OrderSaga.FakeGateway;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("fake-gateway");
builder.AddServiceDatabase<GatewayDbContext>();

var app = builder.Build();
app.MapHealthEndpoints();

return await app.RunServiceAsync<GatewayDbContext>(args);
