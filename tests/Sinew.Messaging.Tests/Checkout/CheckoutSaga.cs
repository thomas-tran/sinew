using System;
using System.Text.Json.Serialization;

namespace Sinew.Messaging.Tests.Checkout;

// Messages of the checkout flow (architecture section 7.8). Orders owns the saga; Inventory, Payments and Shipping are other services.
public sealed record StockReserved(Guid OrderId);

public sealed record StockReservationFailed(Guid OrderId);

public sealed record AuthorizePayment(Guid OrderId, decimal Amount);

public sealed record PaymentAuthorized(Guid OrderId);

public sealed record PaymentDeclined(Guid OrderId);

public sealed record VoidPayment(Guid OrderId);

public sealed record ReleaseStock(Guid OrderId);

public sealed record StockReleased(Guid OrderId);

public sealed record OrderConfirmed(Guid OrderId);

public sealed record OrderShipped(Guid OrderId);

public sealed record OrderCancelled(Guid OrderId, string Reason);

public sealed class CheckoutState : SagaState
{
    public Guid OrderId { get; set; }

    public string Stage { get; set; } = "";

    public string? CancelReason { get; set; }
}

[JsonSerializable(typeof(StockReserved))]
[JsonSerializable(typeof(StockReservationFailed))]
[JsonSerializable(typeof(AuthorizePayment))]
[JsonSerializable(typeof(PaymentAuthorized))]
[JsonSerializable(typeof(PaymentDeclined))]
[JsonSerializable(typeof(VoidPayment))]
[JsonSerializable(typeof(ReleaseStock))]
[JsonSerializable(typeof(StockReleased))]
[JsonSerializable(typeof(OrderConfirmed))]
[JsonSerializable(typeof(OrderShipped))]
[JsonSerializable(typeof(OrderCancelled))]
[JsonSerializable(typeof(CheckoutState))]
internal sealed partial class CheckoutJsonContext : JsonSerializerContext
{
}

/// <summary>The saga definition: name, state codec, correlation, handlers, timeout and retention.</summary>
public sealed partial class CheckoutSaga
{
    public const string Name = "checkout";

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    #region checkout-definition
    public static SagaDefinition<CheckoutSaga, CheckoutState> Definition() =>
        new SagaDefinition<CheckoutSaga, CheckoutState>(Name, static () => new CheckoutSaga(), CheckoutJsonContext.Default.CheckoutState)
        {
            Timeout = Timeout,
            Retention = TimeSpan.FromDays(7),
        }
        .StartedBy<OrderPlaced>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<StockReserved>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<StockReservationFailed>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<PaymentAuthorized>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<PaymentDeclined>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<StockReleased>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .Handles<OrderShipped>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m))
        .OnTimeout(static saga => saga.OnTimeout())
        .NotFound<PaymentAuthorized>(static (m, ctx) => ctx.Send(new VoidPayment(m.OrderId)));
    #endregion checkout-definition
}

/// <summary>
/// The checkout saga of architecture section 7.8. Handlers guard on <see cref="CheckoutState.Stage"/> because replies from
/// different services can arrive in any order: a payment that is authorized after the order was cancelled is voided, a timeout
/// after confirmation is ignored, and compensation starts only once.
/// </summary>
#region checkout-saga
public sealed partial class CheckoutSaga : Saga<CheckoutState>
{
    public void Handle(OrderPlaced m)
    {
        if (State.Stage.Length > 0)
        {
            return; // A second OrderPlaced for the same order is a duplicate start.
        }

        State.OrderId = m.OrderId;
        State.Stage = "Placed";
        Send(new ReserveStock(m.OrderId, m.Sku, m.Quantity));
    }

    public void Handle(StockReserved m)
    {
        if (State.CancelReason is not null)
        {
            Send(new ReleaseStock(m.OrderId)); // The reservation overtook the cancellation: give the stock back.
            return;
        }

        if (State.Stage == "Placed")
        {
            State.Stage = "StockReserved";
            Send(new AuthorizePayment(m.OrderId, 42m));
        }
    }

    public void Handle(StockReservationFailed m)
    {
        if (State.Stage == "Placed")
        {
            Cancel("out-of-stock");
        }
    }

    public void Handle(PaymentAuthorized m)
    {
        if (State.Stage is "Compensating" or "Cancelled")
        {
            Send(new VoidPayment(m.OrderId));
            return;
        }

        if (State.Stage == "StockReserved")
        {
            State.Stage = "Confirmed";
            Publish(new OrderConfirmed(m.OrderId));
        }
    }

    public void Handle(PaymentDeclined m) => Compensate("payment-declined");

    public void Handle(StockReleased m)
    {
        if (State.Stage == "Compensating")
        {
            Cancel(State.CancelReason ?? "cancelled");
        }
    }

    public void Handle(OrderShipped m)
    {
        if (State.Stage == "Confirmed")
        {
            State.Stage = "Shipped";
            Complete();
        }
    }

    public void OnTimeout()
    {
        if (State.Stage is "Placed" or "StockReserved")
        {
            Compensate("timeout");
        }
    }

    private void Compensate(string reason)
    {
        if (State.Stage is "Compensating" or "Cancelled" or "Shipped" or "Confirmed")
        {
            return;
        }

        State.CancelReason = reason;
        State.Stage = "Compensating";
        Send(new ReleaseStock(State.OrderId));
    }

    private void Cancel(string reason)
    {
        State.CancelReason = reason;
        State.Stage = "Cancelled";
        Complete(new OrderCancelled(State.OrderId, reason));
    }
}
#endregion checkout-saga
