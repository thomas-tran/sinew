using System;
using System.Text.Json.Serialization;
using AspireShop.Common;
using Microsoft.Extensions.Configuration;
using Sinew.Messaging;

namespace AspireShop.Notifications;

public sealed class OrderSagaState : SagaState
{
    public Guid OrderId { get; set; }

    /// <summary><c>Placed</c>, <c>Confirmed</c> or <c>Cancelled</c>. Handlers guard on it, because replies can arrive in any order and late.</summary>
    public string Stage { get; set; } = "";
}

[JsonSerializable(typeof(OrderSagaState))]
internal sealed partial class OrderSagaJson : JsonSerializerContext
{
}

/// <param name="Timeout">How long an order may stay unanswered by the inventory before the saga cancels it.</param>
/// <param name="FeedbackDelay">How long after confirmation the feedback request is sent.</param>
/// <param name="TombstoneRetention">How long a completed saga is kept. See <see cref="From"/>.</param>
public sealed record OrderSagaSettings(TimeSpan Timeout, TimeSpan FeedbackDelay, TimeSpan TombstoneRetention)
{
    /// <summary>
    /// Reads the settings. The tombstone lives as long as the inbox window: a duplicate the inbox still recognises must find the
    /// tombstone (Sinew advises "at least as long as the dedupe window" on <c>SagaDefinition.Retention</c>). The window is
    /// configurable, so the saga reads the same setting as the retention loop instead of repeating a number.
    /// </summary>
    public static OrderSagaSettings From(IConfiguration configuration) => new(
        configuration.GetValue("Shop:Saga:OrderTimeout", TimeSpan.FromMinutes(15)),
        configuration.GetValue("Shop:Notifications:FeedbackDelay", TimeSpan.FromDays(3)),
        ShopInfrastructure.InboxWindow(configuration));
}

// #region order-saga
/// <summary>
/// Coordinates one order: ask the inventory for stock, then confirm or cancel, and tell the customer either way. Handlers are
/// synchronous and do no I/O. Send, Publish, Schedule and Complete only record what to do; the runtime applies the effects in
/// the transaction that saves the state, so a handler that runs again after a version conflict has no side effects.
/// </summary>
public sealed class OrderSaga(OrderSagaSettings settings) : Saga<OrderSagaState>
{
    public const string Name = "order";

    public void Handle(OrderPlaced message)
    {
        State.OrderId = message.OrderId;
        State.Stage = "Placed";
        Send(new StockReservationRequested(message.OrderId, message.Sku, message.Quantity));
    }

    public void Handle(StockReserved message)
    {
        switch (State.Stage)
        {
            case "Placed":
                Confirm();
                break;
            case "Cancelled":
                // The reservation arrived after the saga gave up, for example because it waited in the quarantine until an operator
                // replayed it. The saga is completed but its record is kept as a tombstone, so this late message is still handled.
                Send(new StockReleaseRequested(message.OrderId));
                break;
        }
    }

    public void Handle(StockReservationFailed message)
    {
        if (State.Stage == "Placed")
        {
            Cancel(message.Reason);
        }
    }

    public void OnTimeout()
    {
        // A timeout that arrives after the order was decided is ignored: it is a message from the past.
        if (State.Stage == "Placed")
        {
            Cancel("timeout");

            // The request may still be in the inventory's queue or its quarantine. Asking for a release now makes the outcome
            // right whichever way it ends; releasing an order with no reservation changes nothing.
            Send(new StockReleaseRequested(State.OrderId));
        }
    }

    private void Confirm()
    {
        State.Stage = "Confirmed";
        Publish(new OrderStatusChanged(State.OrderId, "confirmed", null));
        Publish(new NotificationRequested(State.OrderId, "order-confirmed"));

        // Delivered later through the same outbox: stored now, sent by the relay once it is due.
        Schedule(new NotificationRequested(State.OrderId, "feedback-request"), settings.FeedbackDelay);
        Complete();
    }

    private void Cancel(string reason)
    {
        State.Stage = "Cancelled";
        Publish(new OrderStatusChanged(State.OrderId, "cancelled", reason));
        Publish(new NotificationRequested(State.OrderId, "order-cancelled"));
        Complete();
    }

    public static SagaDefinition<OrderSaga, OrderSagaState> Definition(OrderSagaSettings settings) =>
        new SagaDefinition<OrderSaga, OrderSagaState>(Name, () => new OrderSaga(settings), OrderSagaJson.Default.OrderSagaState)
        {
            // Starting an instance stages a SagaTimeout due after this time. Completing the saga cancels it.
            Timeout = settings.Timeout,
            Retention = settings.TombstoneRetention,
        }
        .StartedBy<OrderPlaced>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<StockReserved>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<StockReservationFailed>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .OnTimeout(static saga => saga.OnTimeout())
        // After the tombstone is purged a reservation is still stock held for nobody. Give it back.
        .NotFound<StockReserved>(static (m, context) => context.Send(new StockReleaseRequested(m.OrderId)));
}
// #endregion order-saga
