using Microsoft.EntityFrameworkCore;

namespace OrderSaga.Orders;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options);
