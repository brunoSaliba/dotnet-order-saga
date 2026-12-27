using OrderSaga.Orders.Ordering;

namespace OrderSaga.Orders.Api;

public sealed record PlaceOrderRequest(IReadOnlyList<PlaceOrderItem> Items);

public sealed record PlaceOrderItem(string Sku, int Quantity);

public sealed record OrderAcceptedResponse(Guid Id, OrderStatus Status, decimal Total);

public sealed record OrderResponse(
    Guid Id,
    OrderStatus Status,
    decimal Total,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderItemResponse> Items,
    IReadOnlyList<TimelineResponse> Timeline);

public sealed record OrderItemResponse(string Sku, int Quantity, decimal UnitPrice);

public sealed record TimelineResponse(OrderStatus Status, DateTimeOffset OccurredAt);
