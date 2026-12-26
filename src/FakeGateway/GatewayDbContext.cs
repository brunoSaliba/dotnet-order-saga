using Microsoft.EntityFrameworkCore;

namespace OrderSaga.FakeGateway;

public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options);
