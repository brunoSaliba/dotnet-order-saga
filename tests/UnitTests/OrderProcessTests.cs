using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using OrderSaga.Contracts;
using OrderSaga.Orders.Ordering;
using Wolverine;

namespace OrderSaga.UnitTests;

/// <summary>As linhas da tabela de estados da saga, sem banco nem broker.</summary>
public sealed class OrderProcessTests
{
    private static readonly DateTimeOffset PlacedAt = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AnsweredAt = PlacedAt.AddSeconds(3);
    private static readonly NullLogger<OrderProcess> Logger = NullLogger<OrderProcess>.Instance;

    private readonly Order _order = Order.Place([new OrderItem("LAPIS-HB", 2, 1.75m)], PlacedAt);
    private readonly OrderProcess _saga;

    public OrderProcessTests() => _saga = new OrderProcess(_order);

    [Fact]
    public void Reserved_stock_charges_the_order_total()
    {
        Assert.Equal(new ChargePayment(_order.Id, 3.50m), Reserved());

        AssertStatus(OrderStatus.AwaitingPayment, OrderStatus.Pending, OrderStatus.AwaitingPayment);
        Assert.Equal((AnsweredAt, AnsweredAt), (_order.Timeline[^1].OccurredAt, _order.StatusChangedAt));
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
    public void Approved_payment_confirms_the_order_and_ends_the_saga()
    {
        Reserved();

        Approved();

        AssertStatus(OrderStatus.Confirmed, OrderStatus.Pending, OrderStatus.AwaitingPayment, OrderStatus.Confirmed);
        Assert.True(_saga.IsCompleted());
    }

    [Fact]
    public void Declined_payment_only_needs_the_stock_back()
    {
        Reserved();

        AssertMessages(Declined(), [new ReleaseStock(_order.Id)], reminder: 1, TimeSpan.FromSeconds(30));
        Assert.Equal(OrderStatus.Cancelling, _saga.Status);
        Released();

        AssertStatus(OrderStatus.Cancelled, OrderStatus.Pending, OrderStatus.AwaitingPayment, OrderStatus.Cancelling, OrderStatus.Cancelled);
        Assert.True(_saga.IsCompleted());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deadline_undoes_stock_and_payment_and_waits_for_both(bool stockReserved)
    {
        if (stockReserved)
        {
            Reserved();
        }

        AssertMessages(
            Deadline(), [new ReleaseStock(_order.Id), new CancelPayment(_order.Id)], reminder: 1, TimeSpan.FromSeconds(30));
        PaymentCancelled();
        PaymentCancelled();
        Assert.Equal(OrderStatus.Cancelling, _saga.Status);
        Assert.False(_saga.IsCompleted());
        Released();

        Assert.Equal((OrderStatus.Cancelled, OrderStatus.Cancelled), (_saga.Status, _order.Status));
        Assert.True(_saga.IsCompleted());
    }

    [Fact]
    public void Reminder_repeats_only_what_is_missing_and_waits_longer_each_time()
    {
        Deadline();
        AssertMessages(Reminder(1), [new ReleaseStock(_order.Id), new CancelPayment(_order.Id)], reminder: 2, TimeSpan.FromMinutes(1));
        Released();

        AssertMessages(Reminder(2), [new CancelPayment(_order.Id)], reminder: 3, TimeSpan.FromMinutes(2));
        AssertMessages(Reminder(3), [new CancelPayment(_order.Id)], reminder: 4, TimeSpan.FromMinutes(5));
        AssertMessages(Reminder(4), [new CancelPayment(_order.Id)], reminder: 5, TimeSpan.FromMinutes(5));
        // Um lembrete repetido abriria uma segunda sequência.
        Assert.Empty(Reminder(4));
    }

    [Fact]
    public void Message_out_of_turn_changes_nothing()
    {
        Approved();
        Assert.Empty(Declined());
        Released();
        PaymentCancelled();
        Assert.Empty(Reminder(0));
        AssertStatus(OrderStatus.Pending, OrderStatus.Pending);

        Reserved();
        Assert.Null(Reserved());
        Rejected();
        Released();
        PaymentCancelled();
        Assert.Empty(Reminder(0));
        AssertStatus(OrderStatus.AwaitingPayment, OrderStatus.Pending, OrderStatus.AwaitingPayment);

        Deadline();
        Assert.Null(Reserved());
        Rejected();
        Approved();
        Assert.Empty(Declined());
        Assert.Empty(Deadline());
        AssertStatus(OrderStatus.Cancelling, OrderStatus.Pending, OrderStatus.AwaitingPayment, OrderStatus.Cancelling);
        Assert.False(_saga.IsCompleted());
    }

    [Fact]
    public void Ended_order_records_its_duration_once()
    {
        var recorded = new List<(double Seconds, object? Status)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Name == "order_saga.order.duration")
                {
                    current.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) => recorded.Add((seconds, tags[0].Value)));
        listener.Start();

        Reserved();
        Assert.Empty(recorded);
        Approved();
        Approved();

        Assert.Equal([(3, "Confirmed")], recorded);
    }

    private ChargePayment? Reserved() => _saga.Handle(new StockReserved(_order.Id), _order, AnsweredAt, Logger);

    private void Rejected() => _saga.Handle(new StockRejected(_order.Id), _order, AnsweredAt, Logger);

    private void Approved() => _saga.Handle(new PaymentApproved(_order.Id), _order, AnsweredAt, Logger);

    private OutgoingMessages Declined() => _saga.Handle(new PaymentDeclined(_order.Id), _order, AnsweredAt, Logger);

    private OutgoingMessages Deadline() => _saga.Handle(new OrderDeadline(_order.Id), _order, AnsweredAt, Logger);

    private void Released() => _saga.Handle(new StockReleased(_order.Id), _order, AnsweredAt, Logger);

    private void PaymentCancelled() => _saga.Handle(new PaymentCancelled(_order.Id), _order, AnsweredAt, Logger);

    private OutgoingMessages Reminder(int number) => _saga.Handle(new CancellationReminder(_order.Id, number), Logger);

    private void AssertMessages(OutgoingMessages messages, object[] commands, int reminder, TimeSpan wait)
    {
        Assert.Equal(commands, messages.SkipLast(1));
        var scheduled = Assert.IsType<DeliveryMessage<CancellationReminder>>(messages[^1]);
        Assert.Equal(new CancellationReminder(_order.Id, reminder), scheduled.Message);
        Assert.Equal(wait, scheduled.Options.ScheduleDelay);
    }

    private void AssertStatus(OrderStatus current, params OrderStatus[] timeline)
    {
        Assert.Equal(current, _saga.Status);
        Assert.Equal(current, _order.Status);
        Assert.Equal(timeline, _order.Timeline.Select(entry => entry.Status));
    }
}
