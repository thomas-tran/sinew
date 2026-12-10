---
title: "Sagas"
description: "When and how to coordinate a multi-step process with a saga."
type: concept
area: sagas
verified: af13b92
---

# Sagas

::: info Status
Built: lightweight sagas derived from `Saga<TState>` and registered explicitly with `SagaDefinition`, with optimistic concurrency, timeouts, tombstones and a not-found handler, described on [lightweight sagas](/guide/messaging/lightweight-sagas). Not built: the `[Saga]` attribute and generator discovery, analyzers SNW0401 and SNW0402, `Reply`, the one-argument `NotFound` form, and the ordering key from the saga correlation. Sections below that use those are the planned design and say so. Where this page and the lightweight sagas guide differ, the guide and the code win.
:::


A saga coordinates a short business process across several services: it reacts to events, sends commands, waits with a timeout and compensates when something fails. Checkout is the canonical example: reserve stock, authorize payment, confirm the order, and undo the reservation if payment fails or takes too long.

Sinew sagas are deliberately lightweight. Saga handlers are synchronous and do no I/O; they read the incoming message and the saga's state, update the state and emit messages. The framework loads the state, runs the handler, then saves the state and stages the messages in one transaction. For processes that run for days, wait for people or branch widely, use a [workflow engine](/guide/workflows) instead.

## Quick start

<<< @/../samples/AspireShop/AspireShop.Notifications/OrderSaga.cs#order-saga{csharp}

This is a compiled saga from the Aspire shop. Its `Definition` method registers it explicitly, and there is no repository and no `SaveChangesAsync`. The diagram below shows its stages: an order is placed, then confirmed when the inventory reserves the stock, or cancelled when the reservation fails or the timeout passes. The sample has no payment or shipping step.

### Stages of the order saga

![State diagram of OrderSaga: no instance, then Placed when OrderPlaced arrives, then Confirmed on StockReserved or Cancelled on a failure or timeout, and Purged after the retention time.](/diagrams/06-checkout-saga-lifecycle.svg)

<DiagramInteractive name="06-checkout-saga-lifecycle" />

**Reading the diagram.** These are the stages of one order in the `OrderSaga` of the Aspire shop (`samples/AspireShop`). The top row is the main path: no instance, Placed, Confirmed. Cancelled and Purged are below it. The arrows carry no label on the picture; the second line of each state says what enters it, and the table below gives the triggers. The one thing to take away: Confirmed and Cancelled both complete the saga, but the record stays as a tombstone until the retention time passes, so a late message is still handled.

| State | Meaning | Entered when | Left when |
|---|---|---|---|
| No instance | There is no saga record for this order. | Before `OrderPlaced` arrives. | `OrderPlaced` arrives. |
| Placed | `Stage` is `Placed`, the status is `Active`, a timeout is scheduled. | `OrderPlaced` starts the saga, which stages `StockReservationRequested` and a `SagaTimeout`. | `StockReserved`, `StockReservationFailed` or the timeout arrives. |
| Confirmed | `Stage` is `Confirmed`, the status is `Completed`. | `StockReserved` while the stage is `Placed`. The saga publishes `OrderStatusChanged` and `NotificationRequested`, schedules the feedback request and completes, which cancels the timeout. | The retention time passes. |
| Cancelled | `Stage` is `Cancelled`, the status is `Completed`. | `StockReservationFailed`, or the timeout, while the stage is `Placed`. The saga publishes `OrderStatusChanged` and `NotificationRequested` and completes. A timeout also sends `StockReleaseRequested`. | The retention time passes. |
| Purged | The record is deleted. | The retention time passed and the purge ran. | End. |

A `StockReserved` that arrives while the stage is `Cancelled` makes the saga send `StockReleaseRequested`. One that arrives after the record was purged goes to the `NotFound<StockReserved>` handler, which sends the same message. A timeout that arrives after the order was decided is ignored.


## How it works

For every message a saga handles, the saga host (`SagaHost`, run by a receiver you write; the consumer host does not subscribe sagas):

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

> Not built: no compiled example exists, so none is shown.

- `Id` is the correlation value. The framework also sets the property named by `CorrelateBy` (`OrderId`) on your state, so you can use whichever reads better.
- `Version` is the optimistic-concurrency token. Do not set it.
- Everything else is yours. Keep it small: the identifiers and amounts the saga needs to decide and to build its commands. State is serialized with the same source-generated codec as messages.

The store keeps saga state through the saga methods of `IStoreTransaction`, in the same transaction as the outbox rows (see the [store contract](/guide/stores/message-store)). There is no separate saga store interface.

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
| `Reply(reply)` | Stages a reply to the sender of the current message (see [request/reply](/guide/messaging/request-reply)) |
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

> No compiled example is available for this step yet, so none is shown.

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

A message that is not the `StartedBy` type, for a correlation value with no instance and no tombstone, may simply have overtaken the starting message: `StockReserved` can arrive before the saga has consumed `OrderPlaced`, because they travel on different listeners. The runtime therefore retries it, measured from the message time, for `SagaOptions.NotFoundRetryWindow` (default 2 minutes). If the instance still does not exist after that:

- **Without a `NotFound` method**, it is quarantined with reason `SagaNotFound`. An operator sees it with its correlation ID and decides.
- **With a `NotFound` method**, the method runs and the message is settled as handled. The handler takes the message and a `SagaNotFoundContext` (the one-argument form is not built). Use it to drop a message that is safe to drop, or when the late message needs a compensating action: `ctx.Send` and `ctx.Publish` stage messages in the outbox in the same transaction as the dedupe record.

> No compiled example is available for this step yet, so none is shown.

`NotFound` has no saga state and cannot create an instance. Alert on `SagaNotFound` quarantines for payment messages, and size retention so that the two-argument form is a backstop, not the normal path.

## Concurrency

Two messages for the same saga could arrive at once: a `PaymentAuthorized` and the timeout, for example. Two mechanisms stop both from winning:

1. **Ordering by correlation ID.** Planned, not built: the saga correlation is not yet used as the ordering key, so give the saga's messages an ordering key yourself (see [partitioning](/guide/messaging/partitioning#the-key)) if you need one saga instance to see them one at a time.
2. **Optimistic concurrency.** Saving the state checks `Version`. If two messages for the same saga run at once, the second commit fails and its transaction rolls back. The runtime re-runs the handler against the new state up to `SagaOptions.ConflictRetries` times (default 3) before the message is retried through the broker.

A concurrency conflict that outlasts the inline retries is a transient failure: the message is retried under its error policy, against the newly saved state.

## Configuration

In the built model the settings are properties, not attributes. Correlation and the starting message are given when you register the saga ([lightweight sagas](/guide/messaging/lightweight-sagas)).

| Setting | Where | Default |
|---|---|---|
| `Timeout` | `SagaDefinition` | None |
| `Retention` | `SagaDefinition` | 7 days |
| `ConflictRetries` | `SagaOptions` | 3 |
| `NotFoundRetryWindow` | `SagaOptions` | 2 minutes |
| `RecentMessageIds` | `SagaOptions` | 32 |

The `[Saga]` attribute with `CorrelateBy`, `StartedBy`, `Timeout` and `Retention` is the planned design. There is no per-message error policy or `OnPoison` setting.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Crash before commit | Message redelivered; handler runs again; no partial state |
| Crash after commit, before settle | Redelivered; dedupe record found; settled as duplicate |
| Concurrent messages for one instance | Concurrency check; loser retried |
| Payment gateway down | Payments retries with backoff; after 15 minutes the saga compensates and releases the stock |
| Handler throws | The message is retried by the consumer; when retries are exhausted it is rejected |
| Message for unknown instance | `NotFound` if declared, else quarantined as `SagaNotFound` |
| Late reply after completion | Handled against the tombstone |
| Late reply after tombstone expiry | `NotFound` or quarantine |

## Testing

`TestHost` does not wire messaging, so it does not run sagas. Build the provider with `AddSinewMessaging`, the in-memory store and the in-memory transport and a fake `TimeProvider`, as the saga tests in `tests/Sinew.Messaging.Tests/Checkout` do. See [testing](/guide/testing#testing-messaging).

> No compiled example is available for this step yet, so none is shown.

Test each late-reply row in the table above; they are where saga bugs live. The concurrency check and the store are covered by the store conformance cases and the framework's own tests; deterministic simulation is not built.

## When to move to a workflow engine

Lightweight sagas suit short, mostly linear flows measured in minutes. Move a process to Durable Task, Temporal or Dapr Workflow when it:

- passes about **five steps**, or has many branches (returns, fraud review);
- needs **human input** (a warehouse inspection, a manual fraud decision);
- runs for **days or weeks**, with many timers;
- needs **versioned** process definitions running side by side;
- needs a visual history of each instance for support staff.

The messages stay the same: Sinew messages start and signal workflows, and workflow activities send Sinew commands. See [workflows](/guide/workflows).

## Related

- [Order saga diagram](/diagrams/06-checkout-saga-lifecycle.html) (opens the interactive version in a new tab)
- [Saga design](/design/sagas)
- [Partitioning and ordering](/guide/messaging/partitioning)
- [Scheduling](/guide/messaging/scheduling)
- [Workflows](/guide/workflows)
- [Testing](/guide/testing)
