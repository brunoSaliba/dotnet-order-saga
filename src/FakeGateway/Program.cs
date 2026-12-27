using OrderSaga.FakeGateway;
using OrderSaga.FakeGateway.Charging;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("fake-gateway");
builder.AddServiceDatabase<GatewayDbContext>();
builder.Services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.Section)
    .Validate(options => Enum.IsDefined(options.Mode), "Gateway:Mode deve ser Approve ou Decline.")
    .ValidateOnStart();

var app = builder.Build();
app.MapHealthEndpoints();
app.MapCharges();

return await app.RunServiceAsync<GatewayDbContext>(args);
