using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderSaga.Orders.Ordering;

namespace OrderSaga.Orders.Api;

internal static class OrderEndpoints
{
    private const int MaxBodyBytes = 16 * 1024;

    public static WebApplicationBuilder AddOrderApi(this WebApplicationBuilder builder)
    {
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = MaxBodyBytes);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            // Campo desconhecido, repetido, ausente ou nulo é erro do cliente, e não algo para ignorar em silêncio.
            options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.AllowDuplicateProperties = false;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        // Em desenvolvimento, o padrão responderia a um JSON inválido com os detalhes da exceção.
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<OrderPlacement>();

        return builder;
    }

    public static WebApplication MapOrderApi(this WebApplication app)
    {
        // Todo erro, inclusive o inesperado, sai como ProblemDetails e sem detalhes internos.
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.MapPost("/orders", PlaceAsync);
        app.MapGet("/orders/{id:guid}", GetAsync).WithName("GetOrder");

        return app;
    }

    private static async Task<IResult> PlaceAsync(
        [FromHeader(Name = PlaceOrderValidation.KeyHeader)] string? key,
        PlaceOrderRequest request,
        OrderPlacement placement,
        CancellationToken cancellationToken)
    {
        var errors = PlaceOrderValidation.Validate(key, request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var lines = request.Items.Select(item => new OrderLine(item.Sku, item.Quantity)).ToList();

        return await placement.PlaceAsync(key!, lines, cancellationToken) switch
        {
            PlacementResult.Accepted(var order) => Results.AcceptedAtRoute(
                "GetOrder", new { id = order.Id }, new OrderAcceptedResponse(order.Id, order.Status, order.Total)),
            PlacementResult.KeyUsedWithOtherContent => Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                detail: "Esta chave de idempotência já foi usada com outro conteúdo."),
            PlacementResult.UnknownProducts(var skus) => Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["items"] = [$"Produtos fora do catálogo: {string.Join(", ", skus)}."],
            }),
            var other => throw new InvalidOperationException($"Resultado sem resposta HTTP: {other.GetType().Name}."),
        };
    }

    private static async Task<IResult> GetAsync(Guid id, OrdersDbContext db, CancellationToken cancellationToken)
    {
        var order = await db.Orders
            .AsNoTracking()
            .Include(row => row.Items.OrderBy(item => item.Id))
            .Include(row => row.Timeline.OrderBy(entry => entry.Id))
            .AsSingleQuery()
            .SingleOrDefaultAsync(row => row.Id == id, cancellationToken);

        return order is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Pedido não encontrado.")
            : Results.Ok(new OrderResponse(
                order.Id,
                order.Status,
                order.Total,
                order.CreatedAt,
                [.. order.Items.Select(item => new OrderItemResponse(item.Sku, item.Quantity, item.UnitPrice))],
                [.. order.Timeline.Select(entry => new TimelineResponse(entry.Status, entry.OccurredAt))]));
    }
}
