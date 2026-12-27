using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace OrderSaga.FakeGateway.Charging;

public sealed record ChargeRequest(Guid Key, decimal Amount);

/// <param name="Result"><c>approved</c>, <c>declined</c> ou <c>voided</c>.</param>
public sealed record ChargeResponse(string Result);

/// <summary>
/// O gateway de pagamento de mentira. Cobrança e anulação da mesma chave acontecem uma de cada vez: as duas
/// começam criando a linha única da chave e a travam até o fim da transação.
/// </summary>
public static class ChargeEndpoints
{
    public static void MapCharges(this IEndpointRouteBuilder app)
    {
        var charges = app.MapGroup("/charges").AddEndpointFilter<SimulatedFailures>();
        charges.MapPost("", ChargeAsync);
        charges.MapPost("{key:guid}/void", VoidAsync);
    }

    private static async Task<IResult> ChargeAsync(
        ChargeRequest request, GatewayDbContext db, IOptions<GatewayOptions> options, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty || !IsValid(request.Amount))
        {
            return Results.BadRequest();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var decision = options.Value.Mode == GatewayMode.Approve ? ChargeStatus.Approved : ChargeStatus.Declined;
        var isNew = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO charges (key, amount, status) VALUES ({request.Key}, {request.Amount}, {decision.ToString()}) ON CONFLICT DO NOTHING",
            cancellationToken) == 1;
        var charge = await db.LockChargeAsync(request.Key, cancellationToken);

        // Uma chave anulada responde "voided" seja qual for o valor: a anulação pode ter chegado antes dele.
        if (charge.Status != ChargeStatus.Voided && charge.Amount != request.Amount)
        {
            return Results.Conflict();
        }

        if (isNew && charge.Status == ChargeStatus.Approved)
        {
            db.LedgerEntries.Add(new LedgerEntry(charge.Key, LedgerEntryType.Charge, request.Amount));
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return ToResult(charge);
    }

    private static async Task<IResult> VoidAsync(Guid key, GatewayDbContext db, CancellationToken cancellationToken)
    {
        if (key == Guid.Empty)
        {
            return Results.BadRequest();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO charges (key, status) VALUES ({key}, {nameof(ChargeStatus.Voided)}) ON CONFLICT DO NOTHING",
            cancellationToken);
        var charge = await db.LockChargeAsync(key, cancellationToken);
        if (charge.Void() is { } refund)
        {
            db.LedgerEntries.Add(refund);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return ToResult(charge);
    }

    private static IResult ToResult(Charge charge) =>
        Results.Ok(new ChargeResponse(charge.Status.ToString().ToLowerInvariant()));

    // Mais de duas casas seriam arredondadas ao gravar, e a repetição da mesma chamada pareceria ter outro valor.
    private static bool IsValid(decimal amount) =>
        amount is > 0 and < 10_000_000_000m && decimal.Round(amount, 2) == amount;
}
