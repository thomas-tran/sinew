---
title: "Sagas"
description: "When and how to coordinate a multi-step process with a saga."
type: concept
area: sagas
verified: 3a2d6c4
---

# Sagas

::: info Status
Built and tested in memory and on PostgreSQL. Tested on .NET 10 and .NET 11. A saga is a class derived from `Saga<TState>`, registered explicitly with `SagaDefinition`; the wiring is on [lightweight sagas](/guide/messaging/lightweight-sagas). Not built: the `[Saga]` attribute and generator discovery, analyzers SNW0401 and SNW0402, `Reply`, the one-argument `NotFound` form and the saga correlation as the ordering key. Those and the payment and shipping steps of the original checkout design are kept in [saga design](/design/sagas). Where this page and the lightweight sagas guide differ, the guide and the code win.
:::

A saga coordinates a short business process across several services: it reacts to events, sends commands, waits with a timeout and compensates when something fails. The order saga of the Aspire shop is the example: reserve stock, confirm the order, and cancel it and release the stock if the reservation fails or takes too long.

Sinew sagas are deliberately lightweight. Saga handlers are synchronous and do no I/O; they read the incoming message and the saga's state, update the state and emit messages. The framework loads the state, runs the handler, then saves the state and stages the messages in one transaction. For processes that run for days, wait for people or branch widely, use a workflow engine outside Sinew: [workflows](/guide/workflows) says what is not built.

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

For every message a saga handles, the saga host (`SagaHost`, which `SubscribeSagas` runs for you):

1. Reads the correlation value from the message: the function given to `StartedBy` or `Handles` (`OrderId` in the sample).
2. Loads the saga state for that value, or creates it if the message is the `StartedBy` type.
3. Calls the matching handler synchronously.
4. Saves the state with an optimistic-concurrency check on `Version`, and stages every message the handler emitted in the outbox, in the transaction that also holds the consumer's dedupe record.
5. Settles the incoming message with the broker.

Before step 1, `[Access]` on the contract is checked against the `Workload` caller of the consumer, as for an event handler ([access](/guide/security/access)).

If anything fails before commit, nothing happened: no state change, no outgoing messages. If the process crashes after commit, the redelivered message is recognised as a duplicate. A saga can therefore never update its state without sending its commands, or send commands for a state it did not save. The step-by-step order, including the version-conflict retry, is on [lightweight sagas](/guide/messaging/lightweight-sagas#handling-one-message).

## Saga state

The state is a class derived from `SagaState`, with a source-generated JSON codec (`OrderSagaState` and `OrderSagaJson` in the sample).

- `Id` is the instance ID, set by the framework. `Version` is the optimistic-concurrency token. Do not set either.
- Everything else is yours. Keep it small: the identifiers and values the saga needs to decide and to build its commands.

The store keeps saga state through the saga methods of `IStoreTransaction`, in the same transaction as the outbox rows (see the [store contract](/guide/stores/message-store)). There is no separate saga store interface.

## Correlation and starting

Correlation is a function that returns a string. You give one for each message type when you register the saga: `StartedBy<TMessage>(correlate, handle)` and `Handles<TMessage>(correlate, handle)`. The runtime combines the value with the tenant and the saga name, so the same `OrderId` in two tenants is two instances. Nothing checks at build time that every message has the property you read; the lambda is ordinary code, and there is no analyzer for it.

`StartedBy` names the message that creates a new instance. When it arrives:

- If no instance exists for its correlation value, one is created with default state, then the handler runs.
- If an instance exists (the same order placed twice with a new message ID, or a replay), the handler runs against it. Write the start handler so that running it twice is harmless.

A redelivery of the same message (same message ID) never reaches the handler a second time; the dedupe record stops it. `Handles` runs on existing instances only.

The saga consumes `OrderPlaced` through its own receiver, after the order commits, like any other subscriber. It is not called inline from the code that placed the order.

## Handlers

| Registration | Handler | When it runs |
|---|---|---|
| `StartedBy<T>(correlate, handle)` | `Action<TSaga, T>` | For the message that starts the saga |
| `Handles<T>(correlate, handle)` | `Action<TSaga, T>` | For each other message type the saga handles |
| `OnTimeout(handle)` | `Action<TSaga>` | When `Timeout` elapses before the saga completes |
| `NotFound<T>(handle)` | `Action<T, SagaNotFoundContext>` | When a non-starting message arrives and no instance or tombstone exists, after the retry window |

Inside a handler you use the base class methods:

| Method | Effect |
|---|---|
| `Send(command)` | Stages a command (local or remote) with the state |
| `Publish(evt)` | Stages an event |
| `Schedule(message, delay)` | Stages a message for later delivery, usually to the saga itself |
| `Complete()` | Marks the saga complete; it becomes a tombstone |
| `Complete(finalEvent)` | Publishes `finalEvent`, then completes |

### No async, no I/O

Saga handlers are `Action` delegates, so they cannot be `async`, and they must not do I/O (database calls, `HttpClient`, injected services that do I/O). Nothing enforces the second rule: the analyzer SNW0401 is not built, so it is a convention that review has to keep.

It is what keeps sagas correct. A handler that called a payment gateway directly would charge the card before the saga's state was saved; a crash in between would charge it again on redelivery. Instead, the saga sends a command, the service that owns the gateway does the I/O with an idempotency key, and the saga reacts to the result event. Every step is durable and every effect is applied once.

If a decision needs data the saga does not have, put that data in the message that starts the step, or in the saga's state when it first sees it.

## Timeouts

`Timeout` on the definition starts a timer when the saga is created. If the saga has not completed when it elapses, `OnTimeout` runs. The timeout is a scheduled message to the saga, staged in the same transaction that created the state, so it survives restarts.

- The timeout is measured from the start, not from the last message.
- Completing the saga cancels the pending timeout.
- A timeout that arrives after the order was decided is a message from the past: the sample's `OnTimeout` ignores it unless the stage is still `Placed`.

For other deadlines, schedule a message to the saga yourself with `Schedule`, as the sample does for the feedback request. Only the saga timeout is cancelled when the saga completes; check the state when any other scheduled message arrives.

## Compensation

Compensation is how a saga undoes completed steps when a later one fails. In the order saga:

1. The reservation fails, or the timeout passes.
2. The saga records the cancellation, publishes the status change and completes.
3. On a timeout it also sends `StockReleaseRequested`, because the reservation may still be in the inventory's queue.

Compensating commands must be **idempotent** at the receiver, because the saga may send them more than once. The sample's comment says that releasing an order with no reservation changes nothing.

## Late replies

Messages can arrive after the saga stopped waiting for them. The saga must decide what they mean. In the order saga:

| Late message | Arrives when | Reaction |
|---|---|---|
| `StockReserved` | Stage is `Cancelled` | Sends `StockReleaseRequested`: stock is held for a cancelled order |
| `StockReserved` | After the record was purged | The `NotFound<StockReserved>` handler sends the same message |
| `StockReservationFailed` | Stage is not `Placed` | Ignored: the order was already decided |
| Timeout | Stage is not `Placed` | Ignored |

Handlers guard on the stage for this reason. Without the guard, a late `StockReserved` would confirm an order that was already cancelled.

## Tombstones

After `Complete()`, the framework keeps the saga state as a **tombstone** for the retention window instead of deleting it. A late message for a completed saga still reaches it: the handler runs against the final state and can still `Send`. Calling `Complete` again on a tombstone does nothing, and its final event is not published a second time.

| Setting | Where | Default |
|---|---|---|
| `Retention` | `SagaDefinition` | 7 days |

Choose a retention at least as long as the consumer's dedupe window, and longer than the latest a reply can realistically arrive, including broker redelivery and operator replay. The sample reads the same setting as its inbox retention for that reason.

## NotFound

A message that is not the `StartedBy` type, for a correlation value with no instance and no tombstone, may simply have overtaken the starting message: `StockReserved` can arrive before the saga has consumed `OrderPlaced`, because they travel on different routes. The runtime therefore retries it, measured from the message time, for `SagaOptions.NotFoundRetryWindow` (default 2 minutes). If the instance still does not exist after that:

- **Without a `NotFound<T>` handler**, the message is rejected as `SagaNotFound`; it is parked in the quarantine only when the subscription sets `QuarantineRejected`.
- **With a `NotFound<T>` handler**, the handler runs and the message is settled as handled. It takes the message and a `SagaNotFoundContext` (the one-argument form is not built). Use it to drop a message that is safe to drop, or when the late message needs a compensating action: `context.Send` and `context.Publish` stage messages in the outbox in the same transaction as the dedupe record.

`NotFound` has no saga state and cannot create an instance. Alert on `SagaNotFound` rejections, and size retention so that the handler is a backstop, not the normal path.

## Concurrency

Two messages for the same saga could arrive at once: a `StockReserved` and the timeout, for example. Optimistic concurrency stops both from winning. Saving the state checks `Version`. If two messages for the same saga run at once, the second commit fails and its transaction rolls back. The runtime re-runs the handler against the new state up to `SagaOptions.ConflictRetries` times (default 3) before the message is retried through the consumer.

Ordering by the saga's correlation is not built. Give the saga's messages an ordering key yourself (see [partitioning](/guide/messaging/partitioning#the-key)) if you need one instance to see them one at a time.

## Configuration

The settings are properties. Correlation and the starting message are given when you register the saga ([lightweight sagas](/guide/messaging/lightweight-sagas)).

| Setting | Where | Default |
|---|---|---|
| `Timeout` | `SagaDefinition` | None |
| `Retention` | `SagaDefinition` | 7 days |
| `ConflictRetries` | `SagaOptions` | 3 |
| `NotFoundRetryWindow` | `SagaOptions` | 2 minutes |
| `RecentMessageIds` | `SagaOptions` | 32 |

The `[Saga]` attribute with `CorrelateBy`, `StartedBy`, `Timeout` and `Retention` is the planned design; see [saga design](/design/sagas). There is no per-message error policy or `OnPoison` setting.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Crash before commit | Message redelivered; handler runs again; no partial state |
| Crash after commit, before settle | Redelivered; dedupe record found; settled as duplicate |
| Concurrent messages for one instance | Concurrency check; loser retried |
| Handler throws | The message is retried by the consumer; when retries are exhausted it is rejected |
| Message for unknown instance | Retried for the window, then `NotFound<T>` if declared, else rejected as `SagaNotFound` |
| Late reply after completion | Handled against the tombstone |
| Late reply after tombstone expiry | `NotFound<T>` or rejection |

## Testing

Two ways work. To run a saga in the consumer host, call `AddSinewMessaging` with the in-memory store and transport, `SubscribeSagas` and `UseHost()` in the `services` argument of `TestHost`, then `StartHostedServicesAsync`. To drive one step at a time, build the provider yourself with a fake `TimeProvider`, as the saga tests in `tests/Sinew.Messaging.Tests/Checkout` do. See [testing](/guide/testing#testing-messaging).

Test each late-reply row in the table above; they are where saga bugs live. The concurrency check and the store are covered by the store conformance cases and the framework's own tests; deterministic simulation is not built.

## When a saga is not enough

Lightweight sagas suit short, mostly linear flows measured in minutes. A process that has many branches, needs human input, runs for days or weeks with many timers, or needs versioned definitions running side by side needs an engine outside Sinew. Sinew has no workflow package and no integration with one; see [workflows](/guide/workflows).

## Related

- [Lightweight sagas](/guide/messaging/lightweight-sagas): wiring, handling order and metrics
- [Order saga diagram](/diagrams/06-checkout-saga-lifecycle.html) (opens the interactive version in a new tab)
- [Saga design](/design/sagas)
- [Partitioning and ordering](/guide/messaging/partitioning)
- [Scheduling](/guide/messaging/scheduling)
- [Workflows](/guide/workflows)
- [Testing](/guide/testing)
