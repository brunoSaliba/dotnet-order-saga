using Microsoft.Extensions.Logging.Abstractions;
using OrderSaga.Contracts;
using OrderSaga.Orders.Ordering;

namespace OrderSaga.UnitTests;

/// <summary>As linhas da tabela de estados da etapa 1, sem banco nem broker.</summary>
public sealed class OrderProcessTests
{
    private static readonly DateTimeOffset PlacedAt = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AnsweredAt = PlacedAt.AddSeconds(3);

    private readonly Order _order = Order.Place([new OrderItem("LAPIS-HB", 2, 1.75m)], PlacedAt);
    private readonly OrderProcess _saga;

    public OrderProcessTests() => _saga = new OrderProcess(_order);

    [Fact]
    public void Reserved_stock_moves_the_order_to_payment()
    {
        Reserved();

        AssertStatus(OrderStatus.AwaitingPayment, OrderStatus.Pending, OrderStatus.AwaitingPayment);
        Assert.Equal(AnsweredAt, _order.Timeline[^1].OccurredAt);
        Assert.False(_saga.IsCompleted());
    }

    [Fact]
    public void Rejected_stock_cancels_the_order_and_ends_the_saga()
    {
        Rejected();

        AssertStatus(OrderStatus.Cancelled, OrderStatus.Pending, OrderStatus.Cancelled);
        Assert.True(_saga.IsCompleted());
    }

    [Fact]
    public void Answer_out_of_turn_changes_nothing()
    {
        Reserved();

        Reserved();
        Rejected();

        AssertStatus(OrderStatus.AwaitingPayment, OrderStatus.Pending, OrderStatus.AwaitingPayment);
        Assert.False(_saga.IsCompleted());
    }

    private void Reserved() =>
        _saga.Handle(new StockReserved(_order.Id), _order, AnsweredAt, NullLogger<OrderProcess>.Instance);

    private void Rejected() =>
        _saga.Handle(new StockRejected(_order.Id), _order, AnsweredAt, NullLogger<OrderProcess>.Instance);

    private void AssertStatus(OrderStatus current, params OrderStatus[] timeline)
    {
        Assert.Equal(current, _saga.Status);
        Assert.Equal(current, _order.Status);
        Assert.Equal(timeline, _order.Timeline.Select(entry => entry.Status));
    }
}
