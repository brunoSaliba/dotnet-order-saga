using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OrderSaga.Contracts;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace OrderSaga.Orders.Ordering;

public sealed record OrderLine(string Sku, int Quantity);

public abstract record PlacementResult
{
    /// <summary>O pedido criado agora ou, se a chave já foi usada com o mesmo conteúdo, o criado antes.</summary>
    public sealed record Accepted(Order Order) : PlacementResult;

    public sealed record KeyUsedWithOtherContent : PlacementResult;

    public sealed record UnknownProducts(IReadOnlyList<string> Skus) : PlacementResult;
}

/// <summary>Cria pedidos, no máximo um por chave de idempotência.</summary>
public sealed class OrderPlacement(IServiceScopeFactory scopes, TimeProvider clock, IOptions<OrderOptions> options)
{
    public async Task<PlacementResult> PlaceAsync(string key, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken)
    {
        var hash = HashOf(lines);

        // A chave vem antes do catálogo: repetir um pedido aceito funciona mesmo que o produto tenha saído de linha.
        if (await FindAsync(key, hash, cancellationToken) is { } earlier)
        {
            return earlier;
        }

        try
        {
            return await CreateAsync(key, hash, lines, cancellationToken);
        }
        catch (DbUpdateException error) when (IsDuplicateKey(error))
        {
            // Outra chamada simultânea com a mesma chave gravou primeiro. Nada desta foi salvo nem enviado.
            return await FindAsync(key, hash, cancellationToken)
                ?? throw new InvalidOperationException("A chave duplicada não foi encontrada.", error);
        }
    }

    private async Task<PlacementResult?> FindAsync(string key, string hash, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();

        var used = await db.IdempotencyKeys.AsNoTracking().SingleOrDefaultAsync(row => row.Key == key, cancellationToken);
        if (used is null)
        {
            return null;
        }

        return used.RequestHash == hash
            ? new PlacementResult.Accepted(await db.Orders.AsNoTracking().SingleAsync(row => row.Id == used.OrderId, cancellationToken))
            : new PlacementResult.KeyUsedWithOtherContent();
    }

    private async Task<PlacementResult> CreateAsync(
        string key, string hash, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<OrdersDbContext>>();
        var db = outbox.DbContext;

        var skus = lines.Select(line => line.Sku).ToArray();
        var prices = await db.Products
            .Where(product => skus.Contains(product.Sku))
            .ToDictionaryAsync(product => product.Sku, product => product.Price, cancellationToken);
        if (prices.Count < skus.Length)
        {
            return new PlacementResult.UnknownProducts([.. skus.Where(sku => !prices.ContainsKey(sku))]);
        }

        var order = Order.Place(lines.Select(line => new OrderItem(line.Sku, line.Quantity, prices[line.Sku])), clock.GetUtcNow());
        db.Add(order);
        db.Add(new IdempotencyKey(key, hash, order.Id));
        db.Add(new OrderProcess(order));

        // Pedido, chave, saga, prazo e comando são gravados na mesma transação. O envio ao broker só começa depois dela;
        // se o broker estiver fora do ar, a mensagem espera no banco.
        await outbox.PublishAsync(new ReserveStock(order.Id, [.. lines.Select(line => new StockRequest(line.Sku, line.Quantity))]));
        await outbox.ScheduleAsync(new OrderDeadline(order.Id), options.Value.Deadline);
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);

        return new PlacementResult.Accepted(order);
    }

    // Calculado do conteúdo já interpretado, em ordem fixa: espaços e ordem dos itens no JSON não mudam o resultado.
    private static string HashOf(IEnumerable<OrderLine> lines)
    {
        var content = string.Join('\n', lines.OrderBy(line => line.Sku, StringComparer.Ordinal).Select(line => $"{line.Sku}:{line.Quantity}"));

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    private static bool IsDuplicateKey(DbUpdateException error) =>
        error.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: OrdersDbContext.IdempotencyKeyConstraint,
        };
}
