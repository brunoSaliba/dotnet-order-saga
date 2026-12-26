using Microsoft.EntityFrameworkCore;

namespace OrderSaga.Inventory;

public sealed class InventoryDbContext(DbContextOptions<InventoryDbContext> options) : DbContext(options);
