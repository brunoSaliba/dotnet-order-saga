using Microsoft.EntityFrameworkCore;

namespace OrderSaga.Payments;

public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options);
