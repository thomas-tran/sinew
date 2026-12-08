---
title: "Sagas"
description: "When and how to coordinate a multi-step process with a saga."
type: concept
area: sagas
verified: af13b92
---

# Sagas

::: info Status
Built today: lightweight sagas with explicit registration, optimistic concurrency, timeouts, tombstones and a not-found handler, described on [lightweight sagas](/guide/messaging/lightweight-sagas). The attribute-and-generator model on this page (`[Saga]`, `Handle(...)` methods found by the generator, analyzers SNW0401 and SNW0402) is the planned design and is not available yet.
:::


A saga coordinates a short business process across several services: it reacts to events, sends commands, waits with a timeout and compensates when something fails. Checkout is the canonical example: reserve stock, authorize payment, confirm the order, and undo the reservation if payment fails or takes too long.

Sinew sagas are deliberately lightweight. Saga handlers are synchronous and do no I/O; they read the incoming message and the saga's state, update the state and emit messages. The framework loads the state, runs the handler, then saves the state and stages the messages in one transaction. For processes that run for days, wait for people or branch widely, use a [workflow engine](/guide/workflows) instead.

## Quick start

```csharp
public sealed class CheckoutState : SagaState
{
    public Guid OrderId { get; set; }          // correlation value, set by the framework
    public decimal Total { get; set; }
    public string Stage { get; set; } = "Placed";
    public string? CancelReason { get; set; }
}

[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00", StartedBy = typeof(OrderPlaced))]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    public void Handle(OrderPlaced e) => State.Total = e.Total;

    public void Handle(StockReserved e)
    {
        if (State.CancelReason is not null)          // reserved after we gave up: undo it
        {
            Send(new ReleaseStock(e.OrderId));
            return;
        }
        State.Stage = "StockReserved";
        Send(new AuthorizePayment(e.OrderId, State.Total));
    }

    public void Handle(StockReservationFailed e) =>
        Complete(new OrderCancelled(e.OrderId, State.CancelReason ?? "OutOfStock"));

    public void Handle(PaymentAuthorized e)
    {
        if (State.CancelReason is not null)          // arrived after a timeout or decline
        {
            Send(new VoidPayment(e.OrderId));
            return;
        }
        State.Stage = "Confirmed";
        Publish(new OrderConfirmed(e.OrderId));
    }

    public void Handle(PaymentDeclined e) => Compensate("PaymentDeclined");

    public void OnTimeout()
    {
        if (State.Stage == "Confirmed") return;      // paid and confirmed: wait for shipping
        Compensate("Timeout");
    }

    public void Handle(StockReleased e) => Complete(new OrderCancelled(e.OrderId, State.CancelReason!));
    public void Handle(OrderShipped e)  => Complete();

    private void Compensate(string reason)
    {
        if (State.CancelReason is not null) return;  // already compensating
        State.CancelReason = reason;
        State.Stage = "Compensating";
        Send(new ReleaseStock(State.OrderId));
    }
}
```

That is the whole saga. There is no registration, no repository and no `SaveChangesAsync`. The [checkout saga diagram](/diagrams/06-checkout-saga-lifecycle.html) shows its states from placed to shipped, with compensation.

## How it works

For every message a saga handles, the consumer host:

1. Reads the correlation value from the message (`OrderId`).
2. Loads the saga state for that value, or creates it if the message is the `StartedBy` type.
3. Calls the matching `Handle` method synchronously.
4. Saves the state with an optimistic-concurrency check on `Version`, stages every message the handler emitted in the outbox, and writes the dedupe record, all in **one transaction**.
5. Settles the incoming message with the broker.

If anything fails before commit, nothing happened: no state change, no outgoing messages. If the process crashes after commit, the redelivered message is recognised as a duplicate. A saga can therefore never update its state without sending its commands, or send commands for a state it did not save.

### The checkout states

| State | Meaning | Leaves by |
|---|---|---|
| Placed | Order and `OrderPlaced` committed; 15-minute timeout started | `StockReserved` → Stock reserved; `StockReservationFailed` → Cancelled |
| Stock reserved | Inventory decremented per SKU | `PaymentAuthorized` → Confirmed; declined or timeout → Compensating |
| Payment retry | Payments is retrying the gateway with backoff (inside Payments; the saga just waits) | Retry → Stock reserved |
| Confirmed | `OrderConfirmed` published to Shipping | `OrderShipped` → Shipped |
| Compensating | `ReleaseStock` sent | `StockReleased` → Cancelled |
| Shipped | Saga complete | Terminal |
| Cancelled | `OrderCancelled` published with the reason | Terminal |

A `PaymentAuthorized` that arrives in Compensating or Cancelled triggers `VoidPayment`.

## Saga state

```csharp
public abstract class SagaState { public Guid Id { get; set; } public int Version { get; set; } }
```

- `Id` is the correlation value. The framework also sets the property named by `CorrelateBy` (`OrderId`) on your state, so you can use whichever reads better.
- `Version` is the optimistic-concurrency token. Do not set it.
- Everything else is yours. Keep it small: the identifiers and amounts the saga needs to decide and to build its commands. State is serialized with the same source-generated codec as messages.

State is stored by the configured message store (`ISagaStore`) in the same database and transaction as the outbox. On Cosmos DB the saga document must share the logical partition of the outbox documents it writes; the partition key is the correlation value.

## Correlation

`[Saga(CorrelateBy = "OrderId")]` names the property that identifies the saga instance. Every message the saga handles must have a property with that name and a compatible type. Analyzer SNW0402 fails the build when one does not:

```text
error SNW0402: CheckoutSaga handles ShipmentDispatched, which has no 'OrderId' property.
  Add an OrderId property to ShipmentDispatched, or stop handling it in CheckoutSaga.
```

Correlation values are scoped by tenant, so the same `OrderId` in two tenants is two saga instances.

## Starting a saga

`StartedBy = typeof(OrderPlaced)` names the message that creates a new instance. When it arrives:

- If no instance exists for its `OrderId`, one is created with default state, then `Handle(OrderPlaced)` runs.
- If an instance exists (the same order placed twice with a new message ID, or a replay), `Handle(OrderPlaced)` runs against it. Write the start handler so that running it twice is harmless.

A redelivery of the same message (same message ID) never reaches the handler a second time; the dedupe record stops it.

The saga consumes `OrderPlaced` through the Orders service's own subscription, after the order commits, like any other subscriber. It is not called inline from `PlaceOrderHandler`.

## Handlers

| Method | Signature | When it runs |
|---|---|---|
| Message handler | `public void Handle(TMessage m)` | For each message type the saga handles |
| Timeout | `public void OnTimeout()` (optional) | When `Timeout` elapses before the saga completes |
| Not found | `public static void NotFound(TMessage m)` or `NotFound(TMessage m, SagaNotFoundContext ctx)` (optional, per message type) | When a non-starting message arrives and no instance or tombstone exists |

Inside a handler you use the base class methods:

| Method | Effect |
|---|---|
| `Send(command)` | Stages a command (local or remote) with the state |
| `Publish(evt)` | Stages an event |
| `Reply(reply)` | Stages a reply to the sender of the current message (see [request/reply](/guide/messaging/request-reply#saga-replies)) |
| `Schedule(message, delay)` | Stages a message for later delivery, usually to the saga itself |
| `Complete()` | Marks the saga complete; it becomes a tombstone |
| `Complete(finalEvent)` | Publishes `finalEvent`, then completes |

### No async, no I/O

Saga handlers return `void`. Analyzer SNW0401 fails the build when a saga handler is `async` or performs I/O (database calls, `HttpClient`, injected services that do I/O):

```text
error SNW0401: CheckoutSaga.Handle(StockReserved) calls IPaymentGateway.AuthorizeAsync.
  Saga handlers must not do I/O. Send a command (for example AuthorizePayment) and
  handle its result event in the saga instead.
```

This is what keeps sagas correct. A handler that called the payment gateway directly would charge the card before the saga's state was saved; a crash in between would charge it again on redelivery. Instead, the saga sends `AuthorizePayment`, Payments does the I/O with an idempotency key, and the saga reacts to `PaymentAuthorized`. Every step is durable and every effect is applied once.

If a decision needs data the saga does not have, put that data in the message that starts the step, or in the saga's state when it first sees it.

## Timeouts

`Timeout = "00:15:00"` starts a timer when the saga is created. If the saga has not completed when it elapses, `OnTimeout()` runs. The timeout is a scheduled message to the saga, staged in the same transaction that created the state, so it survives restarts.

- The timeout is measured from the start, not from the last message.
- Completing the saga cancels the pending timeout.
- In checkout, the timeout only matters until payment is confirmed. After that the saga waits for `OrderShipped`, which can take days, so `OnTimeout` returns early when the stage is `Confirmed`.

For other deadlines, schedule a message to the saga yourself:

```csharp
public void Handle(StockReserved e)
{
    // ...
    Schedule(new RemindCustomerToPay(e.OrderId), TimeSpan.FromMinutes(10));
}

public void Handle(RemindCustomerToPay m)
{
    if (State.Stage == "StockReserved")
        Send(new SendPaymentReminder(m.OrderId));
}
```

Scheduled messages are not cancelled automatically; check the state when they arrive.

## Compensation

Compensation is how a saga undoes completed steps when a later one fails. In checkout:

1. Payment is declined, or the 15-minute timeout passes.
2. The saga records the reason and sends `ReleaseStock`.
3. Inventory releases the stock and publishes `StockReleased`.
4. The saga completes with `OrderCancelled` carrying the reason.

Compensating commands must be **idempotent** at the receiver, because the saga may send them more than once (for example after a late `StockReserved`). Inventory's `ReleaseStock` handler releases only what the order still holds and records that the order was released, so a reservation that arrives afterwards is refused rather than applied.

## Late replies

Messages can arrive after the saga stopped waiting for them. The saga must decide what they mean.

| Late message | Arrives in | Correct reaction |
|---|---|---|
| `PaymentAuthorized` | Compensating or Cancelled | `VoidPayment`: money is held for an order that will not ship |
| `StockReserved` | Compensating or Cancelled | `ReleaseStock` again: stock is held for a cancelled order |
| `StockReservationFailed` | Compensating | Complete with the existing reason |
| `PaymentDeclined` | Compensating | Nothing new: already compensating |

The quick-start saga handles each of these with the `CancelReason` checks. Without them, a late `PaymentAuthorized` would confirm an order whose stock was already released, and a late `StockReserved` would authorize a payment for a cancelled order.

## Tombstones

After `Complete()`, the framework keeps the saga state as a **tombstone** for the retention window instead of deleting it. A late message for a completed saga still reaches it: the handler runs against the final state and can still `Send` (for example `VoidPayment`). Calling `Complete` again on a tombstone does nothing, and its final event is not published a second time.

| Setting | Default |
|---|---|
| `[Saga(Retention = "7.00:00:00")]` | 7 days |

Choose a retention longer than the latest a reply can realistically arrive, including broker redelivery and operator replay. For checkout, that means longer than the payment provider's authorization window.

## NotFound

A message that is not the `StartedBy` type, for a correlation value with no instance and no tombstone, may simply have overtaken the starting message: `StockReserved` can arrive before the saga has consumed `OrderPlaced`, because they travel on different listeners. The consumer host therefore retries it through the store for `Sagas:NotFoundRetryWindow` (default 2 minutes) without parking its ordering key. If the instance still does not exist after that:

- **Without a `NotFound` method**, it is quarantined with reason `SagaNotFound`. An operator sees it with its correlation ID and decides.
- **With a `NotFound` method**, the method runs and the message is settled as handled. Use the one-argument form for messages that are safe to drop, and log why. Use the two-argument form when the late message needs a compensating action: `ctx.Send` and `ctx.Publish` stage messages in the outbox in the same transaction as the dedupe record.

```csharp
public static void NotFound(OrderShipped m) { /* shipment for an order older than retention: nothing to do */ }

public static void NotFound(PaymentAuthorized m, SagaNotFoundContext ctx) =>
    ctx.Send(new VoidPayment(m.OrderId));            // the checkout is long gone: release the money
```

`NotFound` has no saga state and cannot create an instance. Alert on `SagaNotFound` quarantines for payment messages, and size retention so that the two-argument form is a backstop, not the normal path.

## Concurrency

Two messages for the same saga could arrive at once: a `PaymentAuthorized` and the timeout, for example. Two mechanisms stop both from winning:

1. **Ordering by correlation ID.** Every message a saga handles gets the correlation ID as its ordering key (the last rule in [ordering key resolution](/guide/messaging/partitioning#the-ordering-key)). Within a consumer, one saga instance never processes two messages at once, so conflicts do not happen in normal operation.
2. **Optimistic concurrency.** Saving the state checks `Version`. If two messages for the same saga are processed on different instances (they arrived on different transports, or during a rebalance), the second commit fails, its transaction rolls back and the message is retried against the new state.

A concurrency conflict is a transient failure: the message is retried under its error policy, against the newly saved state.

## Configuration

| Setting | Where | Default |
|---|---|---|
| `CorrelateBy` | `[Saga]` | Required |
| `StartedBy` | `[Saga]` | Required |
| `Timeout` | `[Saga]` | None |
| `Retention` | `[Saga]` | 7 days |
| Error policy | `o.Errors.For<TMessage>()` | Global defaults |
| Poison policy | Route `OnPoison` | `OnPoison.ParkKey` (saga messages are ordered) |

Because saga messages are ordered by correlation ID, a poison message parks that saga instance until an operator replays or discards it.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Crash before commit | Message redelivered; handler runs again; no partial state |
| Crash after commit, before settle | Redelivered; dedupe record found; settled as duplicate |
| Concurrent messages for one instance | Concurrency check; loser retried |
| Payment gateway down | Payments retries with backoff; after 15 minutes the saga compensates and releases the stock |
| Handler throws | Error policy; on exhaustion quarantined and the instance's key parked |
| Message for unknown instance | `NotFound` if declared, else quarantined as `SagaNotFound` |
| Late reply after completion | Handled against the tombstone |
| Late reply after tombstone expiry | `NotFound` or quarantine |

## Testing

Use the test host. It runs the real saga store, outbox and timeouts on the in-memory transport and a fake clock.

```csharp
[Fact]
public async Task Declined_payment_releases_stock_and_cancels_the_order()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

    await host.DeliverAsync(new StockReserved(receipt.OrderId));
    await host.DeliverAsync(new PaymentDeclined(receipt.OrderId, "InsufficientFunds"));
    host.Sent<ReleaseStock>().Should().ContainSingle(c => c.OrderId == receipt.OrderId);

    await host.DeliverAsync(new StockReleased(receipt.OrderId));
    host.Published<OrderCancelled>().Should().ContainSingle(e => e.Reason == "PaymentDeclined");
}

[Fact]
public async Task Timeout_compensates_and_a_late_authorization_is_voided()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
    await host.DeliverAsync(new StockReserved(receipt.OrderId));

    host.Time.Advance(TimeSpan.FromMinutes(15));
    await host.ExecuteAndWaitAsync(() => ValueTask.CompletedTask);
    host.Sent<ReleaseStock>().Should().ContainSingle();

    await host.DeliverAsync(new PaymentAuthorized(receipt.OrderId, authId));
    host.Sent<VoidPayment>().Should().ContainSingle(c => c.OrderId == receipt.OrderId);
    host.Published<OrderConfirmed>().Should().BeEmpty();
}

[Fact]
public async Task Confirmed_orders_are_not_compensated_by_the_timeout()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
    await host.DeliverAsync(new StockReserved(receipt.OrderId));
    await host.DeliverAsync(new PaymentAuthorized(receipt.OrderId, authId));

    host.Time.Advance(TimeSpan.FromHours(1));
    await host.ExecuteAndWaitAsync(() => ValueTask.CompletedTask);

    host.Sent<ReleaseStock>().Should().BeEmpty();
}
```

Test each late-reply row in the table above; they are where saga bugs live. The framework's deterministic simulator covers saga transitions under crashes, delays and reordering, so you do not need to test the store or the concurrency check yourself.

## When to move to a workflow engine

Lightweight sagas suit short, mostly linear flows measured in minutes. Move a process to Durable Task, Temporal or Dapr Workflow when it:

- passes about **five steps**, or has many branches (returns, fraud review);
- needs **human input** (a warehouse inspection, a manual fraud decision);
- runs for **days or weeks**, with many timers;
- needs **versioned** process definitions running side by side;
- needs a visual history of each instance for support staff.

The messages stay the same: Sinew messages start and signal workflows, and workflow activities send Sinew commands. See [workflows](/guide/workflows).

## Related

- [Checkout saga diagram](/diagrams/06-checkout-saga-lifecycle.html)
- [Saga design](/design/sagas)
- [Partitioning and ordering](/guide/messaging/partitioning)
- [Scheduling](/guide/messaging/scheduling)
- [Workflows](/guide/workflows)
- [Testing](/guide/testing)
