using OrderSaga.FakeGateway;
using OrderSaga.FakeGateway.Charging;
using OrderSaga.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("fake-gateway");
builder.AddServiceDatabase<GatewayDbContext>();
builder.Services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.Section)
    .Validate(options => Enum.IsDefined(options.Mode), "Gateway:Mode deve ser Approve ou Decline.")
    .Validate(options => options.HasValidLatency(), "Gateway:Latency deve ficar entre 00:00:00 e 00:01:00, em horas:minutos:segundos.")
    .Validate(options => options.HasValidErrorRate(), "Gateway:ErrorRate deve ficar entre 0 e 1.")
    .ValidateOnStart();

var app = builder.Build();
app.MapHealthEndpoints();
app.MapCharges();

return await app.RunServiceAsync<GatewayDbContext>(args);
