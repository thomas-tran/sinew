---
title: Saga design
description: "Design of lightweight sagas: correlation, state machine, timeouts, tombstones and not-found handling, with the generator, state versioning and workflow-engine parts marked as not built."
type: design
area: messaging
verified: 5457b84
---

# Saga design

::: info Status
Built and tested in memory and on PostgreSQL: `Saga<TState>` with effect buffering, `SagaDefinition` registration on a `MessageConsumer` through `SagaHost.Register`, tenant-scoped correlation, optimistic concurrency with inline retries (`SagaOptions.ConflictRetries`, 3), recent-message-ID duplicate check (32), timeouts with a generation check, completion tombstones with purge, and the not-found path with a `NotFound<T>` handler. Tested on .NET 10 and .NET 11. Not verified against a real broker. Not built: the `[Saga]` attribute and the single-argument `NotFound` form and generator discovery, analyzers SNW0401 and SNW0402, `Reply`, preservation of unknown state members, state schema upgrades and `Supersedes`, the `sinew.saga.active` gauge, the single-writer mode, saga correlation as the ordering key, saga subscriptions through the consumer host (the sample wires a `MessageConsumer` and receiver by hand), `Sinew.Workflows.*` packages and every `Sinew:Sagas:*` configuration key. Those sections are marked below. Where this page and the [lightweight sagas guide](/guide/messaging/lightweight-sagas) differ, the guide and the code win.
:::

A saga coordinates a short business process across services: it reacts to messages, keeps a small state, sends commands and compensates on failure. Sinew sagas are deliberately lightweight. Handlers are synchronous and do no I/O; the framework loads state, runs the handler, then saves state and stages outgoing messages in one transaction. Long processes belong in a workflow engine (ADR-004).

## Responsibilities

- Correlate each incoming message to one saga instance through a correlation function the definition gives per message type (the design's `CorrelateBy` property is not built).
- Start, advance, time out and complete instances, following the state machine below.
- Save state and stage outgoing messages atomically, with optimistic concurrency.
- Schedule and cancel timeouts through the store's scheduled messages.
- Keep completed instances as tombstones for a retention window so late replies are handled.
- Evolve saga state across versions without losing data during rolling upgrades (not built).

## Non-goals

- Long-running, human-in-the-loop or heavily branched processes (returns, fraud review). Use the Durable Task, Temporal or Dapr Workflow integration ([workflows](/guide/workflows)).
- Event sourcing of saga state. State is a single document or row.
- I/O inside handlers. Handlers are synchronous methods and the runtime stages their effects; analyzer SNW0401, which would fail the build on I/O, is not built, so this is a convention today.

## Context

Sagas run on a [consumer](/design/consumer-host): `SagaHost.Register(consumer)` registers each `SagaDefinition` as handlers on a `MessageConsumer` around the user's `Saga<TState>` class. Generator discovery and subscription through the host builder are not built, so the application creates the consumer and its receiver (`samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs` does). The diagram shows the stages of the order saga in the Aspire shop. User-facing guidance is in [sagas](/guide/sagas) and the [lightweight sagas guide](/guide/messaging/lightweight-sagas).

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

## Data structures and contracts

### Not built: Public shape

::: warning Not built
The block below is the design. The built shape differs. `Saga<TState>` and `SagaState` exist in `Sinew.Messaging`, and `Send`, `Publish`, `Schedule` and `Complete` buffer their effects as described. Their type constraint is `notnull`, not `IMessage`. There is no `[Saga]` attribute and no `Reply`. A saga is registered with a `SagaDefinition<TSaga, TState>` (name, factory, state JSON type info) whose `StartedBy<T>`, `Handles<T>`, `OnTimeout`, `NotFound<T>`, `Timeout` and `Retention` describe it. `SagaState.Id` and `Version` have internal setters. See the guide for the real code.
:::

The built effect methods, from `Saga<TState>`:

```csharp
protected void Send<T>(T command) where T : notnull;
protected void Publish<T>(T message) where T : notnull;
protected void Schedule<T>(T message, TimeSpan delay) where T : notnull;
protected void Complete();
protected void Complete<T>(T finalEvent) where T : notnull;
```

The design:

```csharp
public abstract class SagaState { public Guid Id { get; set; } public int Version { get; set; } }

public abstract class Saga<TState> where TState : SagaState, new()
{
    protected TState State { get; }
    protected void Send<T>(T command) where T : IMessage;
    protected void Publish<T>(T evt) where T : IEvent;
    protected void Reply<T>(T reply) where T : IMessage;
    protected void Schedule<T>(T message, TimeSpan delay) where T : IMessage;
    protected void Complete();
    protected void Complete<T>(T finalEvent) where T : IEvent;
}

[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00", StartedBy = typeof(OrderPlaced), Retention = "7.00:00:00")]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    // Handle(...) methods, optional OnTimeout(), optional static NotFound(...)
    public static void NotFound(PaymentAuthorized m, SagaNotFoundContext ctx) => ctx.Send(new VoidPayment(m.OrderId));
}
```

`Send`, `Publish`, `Reply`, `Schedule` and `Complete` do not perform anything when called. They append to an **effect buffer** that the framework applies after the handler returns. That is what makes a handler retry safe.

### Not built: Store SPI

::: warning Not built
The saga calls are part of the store transaction, not a separate `ISagaStore`: `IStoreTransaction.LoadSagaAsync(key, ct)`, `InsertSagaAsync(record, ct)` and `UpdateSagaAsync(record, expectedVersion, ct)`. `SagaConflictException` signals a duplicate key or a version mismatch, and the store writes `expectedVersion + 1`. Purge is `IMessageStore.PurgeSagasAsync(maxRecords, ct)`, which deletes completed records whose `PurgeAfter` has passed. `SagaRecord` has `RecentMessageIds` as strings and `TimeoutId` as a string. The block below is the design, not the code.
:::

```csharp
public interface ISagaStore
{
    ValueTask<SagaRecord?> LoadAsync(SagaKey key, CancellationToken ct);
    ValueTask InsertAsync(SagaRecord record, CancellationToken ct);                        // SagaConflictException if the key exists
    ValueTask UpdateAsync(SagaRecord record, int expectedVersion, CancellationToken ct);   // SagaConflictException on version mismatch
    ValueTask<int> PurgeAsync(DateTimeOffset purgeBefore, int maxRecords, CancellationToken ct);
}

public readonly record struct SagaKey(string? Tenant, string SagaType, string CorrelationId);

public sealed record SagaRecord(
    SagaKey Key, Guid Id, int Version, SagaStatus Status, int StateSchemaVersion,
    ReadOnlyMemory<byte> State, IReadOnlyList<Guid> RecentMessageIds,
    ScheduledMessageId? TimeoutId, int TimeoutGeneration,
    DateTimeOffset? CompletedAt, DateTimeOffset? PurgeAfter);

public enum SagaStatus { Active, Completed }
```

In the built code, state, outbox rows, scheduled messages and the consumer's dedupe record commit in one store transaction, and the store keys records by `(tenant, saga type, correlation ID)`; the row layout is in [message store schema](/design/message-store-schema). The Cosmos DB and DynamoDB layouts (one logical partition or partition key per `(tenant, correlation ID)`, written in one transactional batch) are design intent: those stores are not built.

### Not built: Correlation

::: warning Not built
Correlation is a function on the definition that returns a string, combined with the tenant and saga name. SNW0402 and the generated accessors do not exist. Using the correlation ID as the ordering key of a subscription is not built.
:::

- `CorrelateBy` names a property that every message the saga handles must have (SNW0402 otherwise). The generator emits a typed accessor per message type; no reflection.
- The value is normalized to a string (`Guid` in `"D"` format, other types through invariant-culture formatting) and combined with the tenant from the message context. Two tenants with the same order ID never share an instance.
- The framework sets the state's correlation property (`CheckoutState.OrderId`) when the instance starts.
- The correlation ID is also the message's ordering key in the saga's subscriptions (architecture 7.10, rule 4).

## Algorithms

### State machine (framework view)

```mermaid
stateDiagram-v2
    [*] --> Absent
    Absent --> Active: starter message (StartedBy)
    Absent --> Absent: non-starter (NotFound path)
    Active --> Active: Handle(...) / OnTimeout()
    Active --> Completed: Complete() or Complete(finalEvent)
    Completed --> Completed: late message (handled on tombstone)
    Completed --> Purged: PurgeAfter reached
    Purged --> [*]
```

Business states (Placed, Stock reserved, Compensating and so on) live in the user's `TState` fields; the framework tracks only `Active` and `Completed`.

### Not built: Handling one message

::: warning Not built
The built order differs from steps 7 to 9: the saga record is written first (insert, or update with the loaded version), and only then are the effects staged, so a version conflict throws before anything else is in the transaction. The runtime reloads and re-runs up to `SagaOptions.ConflictRetries` times, then the exception reaches the consumer, which rolls back and applies its failure policy. `Reply` is not built. The duplicate check on `RecentMessageIds` counts `sinew.duplicates` with layer `saga`. State is read with the source-generated type info; unknown members are not preserved. The default retention is on `SagaDefinition.Retention` (7 days), and a late message on a completed record still runs the handler and applies its effects, while `Complete` on it changes nothing.
:::

1. The consumer host begins the transaction and writes the dedupe record ([consumer host](/design/consumer-host)).
2. Compute `SagaKey` from the tenant and the correlation accessor.
3. `LoadAsync(key)`.
4. If no record exists:
   - If the message type is declared with `StartedBy`: create `TState` with `Id = Guid.CreateVersion7()`, `Version = 0`, and if the saga declares `Timeout`, stage the timeout message. The built runtime does not set a correlation property on the state; the state holds whatever the handler writes.
   - Otherwise follow the [NotFound path](#notfound).
5. If the message ID is in `RecentMessageIds`: duplicate at layer `saga`; skip the handler and commit only the dedupe record.
6. Deserialize state (preserving unknown members, see [State versioning](#not-built-state-versioning)) and call the generated dispatcher: `Handle(TMessage)` or `OnTimeout()`.
7. Apply the effect buffer:
   - `Send`, `Publish`, `Reply`: stage outbox rows. `Reply` addresses the reply-to and correlation headers of the message being handled.
   - `Schedule`: stage scheduled rows ([scheduling](/design/scheduling)).
   - `Complete`: set `Status = Completed`, `CompletedAt = now`, `PurgeAfter = now + Retention` (`SagaDefinition.Retention`, default 7 days), cancel the timeout (`IStoreTransaction.CancelStagedAsync(TimeoutId, tenant)`), and stage the final event if one was given. On a record that is already `Completed`, `Complete` changes nothing.
8. Append the message ID to `RecentMessageIds` (bounded to `SagaOptions.RecentMessageIds`, oldest dropped).
9. `InsertAsync` (new instance) or `UpdateAsync(record, expectedVersion: loaded.Version)`; the store increments `Version`.
10. Commit, then settle.

On `SagaConflictException` the whole transaction rolls back (state, outbox rows, dedupe record). The runtime reloads and re-runs from step 3, up to `SagaOptions.ConflictRetries` times inline, then the exception goes to the consumer's failure policy. Because the handler only filled a buffer, re-running it has no side effects.

Invariant: a saga instance's state version and the messages it emitted for that version are committed together or not at all.

### Not built: Concurrency and ordering

::: warning Not built
Keyed scheduling by correlation ID is not built for sagas. Concurrency is handled by the version check alone.
:::

Two mechanisms work together:

- **Keyed scheduling.** Within one listener (subscription), the correlation ID is the ordering key, so one instance never runs two messages at once on that listener.
- **Optimistic concurrency.** A saga usually consumes several subscriptions on different transports (for checkout: Kafka `orders` and `inventory`, Service Bus `payments`, plus its own timeouts). Different subscriptions, and different instances owning their partitions, can deliver messages for the same instance concurrently. The version check makes sure only one of them commits per version; the loser retries on the new state.

So "a timeout and a reply arriving together cannot both win" (architecture 7.8) is guaranteed by the version check, not by scheduling.

### Timeouts

1. On start, when `Timeout` is declared, the runtime stages an internal scheduled message `sinew.saga-timeout` (version 1) with `(saga type, correlation ID, saga ID, timeout generation)`, due at `now + Timeout`. The contract is registered with `AddSagaTimeouts(destination)`, and the destination must be one the saga's consumer listens on. The staged message ID is stored in `TimeoutId`.
2. When it is delivered, the runtime checks that the instance exists, is `Active`, has the same saga ID and the same `TimeoutGeneration`. Otherwise it is stale: handled with no effect and counted in `sinew.saga.timeout.stale`.
3. A valid timeout calls the `OnTimeout` handler and bumps the generation. The timeout is not rescheduled unless the handler calls `Schedule`. A timeout for a saga that has no `OnTimeout` handler does nothing.
4. `Complete` cancels the timeout in the same transaction. If cancellation is too late (the row was already promoted for delivery), step 2 discards it.

Custom timers use `Schedule(new CheckPaymentStatus(State.OrderId), TimeSpan.FromMinutes(5))`; they are ordinary scheduled messages correlated by the function the definition gives for that message type.

### Not built: Late replies and tombstones

::: warning Not built
Built: tombstones, `PurgeAfter` from the definition retention (7 days), handling on the tombstone, and purge in the host maintenance loop (`MessagingHostOptions.SagaPurgeBatchSize`, default 500, every `MaintenanceInterval`, default one minute). Not built: `Sagas:DefaultRetention`, the startup warning about retention and partition drop. Where this section says `[Saga(Retention = ...)]`, the built setting is `SagaDefinition.Retention`.
:::

After `Complete`, the record stays as a tombstone until `PurgeAfter`. A late message is delivered to the handler with the tombstone's state, so the handler can react. In the Aspire shop, a `StockReserved` that arrives after a timeout or a failure finds the stage `Cancelled` and sends `StockReleaseRequested` instead of confirming the order.

- `[Saga(Retention = ...)]` defaults to 7 days (overridable globally with `Sagas:DefaultRetention`), meant to be at least the consumer's dedupe retention, so a redelivered message never outlives both its dedupe record and its tombstone. The built inbox keeps every record unless `RetentionOptions.Inbox` is set.
- Startup warns if tombstone retention is shorter than dedupe retention or than the broker's redelivery horizon.
- A purge job deletes tombstones in batches (`PurgeAsync`, by partition drop where the store supports time partitioning).

### NotFound

A non-starter message that finds neither an instance nor a tombstone can mean two things: it overtook the starter (they can travel on different routes), or it arrived after the tombstone was purged.

1. **Overtaken starter.** While the message is younger than `SagaOptions.NotFoundRetryWindow` (default 2 minutes, measured from the message time), the runtime throws `SagaNotFoundException`. The consumer's failure policy then decides: with the default policy the message is retried with a growing delay and is rejected as `RetriesExhausted` after `MaxDeliveryAttempts` deliveries (5), which can be sooner than the window. Use a policy whose attempts cover the window, or an ordered subscription's in-process retry, if the starter can be late. Each throw counts `sinew.saga.not_found` with result `retried`.
2. **Window over.** If the definition declares `NotFound<TMessage>(Action<TMessage, SagaNotFoundContext>)`, it is called with a context whose `Send` and `Publish` stage messages in the same transaction as the consumer's dedupe record, and the message is handled (result `ignored`). The handler has no state and cannot start an instance. The Aspire shop's `OrderSaga` uses it to release the stock of a `StockReserved` that arrives after the tombstone was purged. Otherwise the message is rejected with reason `SagaNotFound` (result `quarantined`, and written to quarantine when the subscription has it on). The reason text carries only the length of the correlation ID, because the ID may be a business identifier.

Declare the starter with `StartedBy`. A message type registered with `Handles` cannot start an instance, so a message arriving after the purge reaches `NotFound` instead of creating a new, empty instance. The design's single-argument `static void NotFound(TMessage m)` form is not built.

### Compensation is order-tolerant

The framework orders messages per key within one subscription only (see [consumer host](/design/consumer-host)). A compensating command and the action it undoes can travel on different routes, so a release can overtake the reservation it undoes. The saga guide makes these rules mandatory, because the framework cannot enforce them across routes:

- Compensating handlers are idempotent and order-tolerant at the receiver. A handler that releases stock releases whatever the order still holds and records the order as released; a reservation that arrives afterwards is refused.
- Saga handlers guard on their own state. The `OrderSaga` of the Aspire shop keeps a `Stage` field: a timeout after `Confirmed` is ignored, and a `StockReserved` that arrives after the order was cancelled sends `StockReleaseRequested`.

### Not built: State versioning

::: warning Not built
None of this is built. Put `[JsonExtensionData]` on your state type if you need unknown members kept. State schema upgrades, `Supersedes` and the manifest gate for state types do not exist.
:::

Saga state is serialized with the source-generated codec and stored with `StateSchemaVersion`.

- **Additive changes** (new optional fields) need nothing. Saga state types are part of the manifest and go through the same compatibility gate as messages ([versioning and compatibility](/design/versioning-and-compatibility)).
- **Unknown members are preserved.** During a rolling upgrade an old instance can load state written by a new one. The framework keeps members it does not recognize in a side bag and writes them back on save, so an old binary never erases a field added by a new one.
- **Breaking changes** use a side-by-side saga type. `[Saga(..., Supersedes = typeof(CheckoutSaga))]` on `CheckoutSagaV2` means: starters create V2 instances; other messages go to whichever type has an instance for the correlation ID (V1 first). When no V1 instances remain active and their tombstones have been purged, V1 is deleted.
- Renaming the saga type or the correlation property is a breaking change.

### Not built: Workflow-engine boundary

::: warning Not built
The decision table is guidance. The `Sinew.Workflows.*` packages do not exist; Durable Task and Temporal integrations are not built.
:::

| Use a saga when | Use a workflow engine when |
|---|---|
| ≤ about five steps, minutes to hours | Days or weeks, or many branches |
| No human input | Human approval or external waits |
| State fits one small document | Large or growing history |
| One team owns the flow | Versioned workflow definitions across teams |

The `Sinew.Workflows.*` packages connect the two worlds without sharing state:

- A message handler starts a workflow with an ID derived from the message's correlation ID (idempotent start).
- Integration events are forwarded to running workflows as signals.
- Workflow activities call `IDispatcher` as a `Workload` caller, passing the activity ID as the idempotency key.
- The workflow engine owns its state and history. `ISagaStore` is not involved.

Moving a flow from a saga to a workflow: route new starters to the workflow, and let existing saga instances finish.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Timeout and reply processed concurrently | Version mismatch on update | Loser rolls back and re-runs on new state | One transition per version |
| Two starters at once | Unique key on insert | Loser retries and handles as a normal message | One instance per correlation |
| Duplicate reply | Consumer dedupe record, then `RecentMessageIds` | Skipped | Effect applied once |
| Reply after completion | Tombstone found | Handler runs on tombstone (for example `VoidPayment`) | Late messages not lost |
| Message overtakes its starter | No record, not a starter | `SagaNotFoundException` until the retry window passes, retried by the failure policy | Starter not blocked |
| Message after tombstone purge | No record after the retry window | `NotFound(m, ctx)` stages compensation, or quarantine `SagaNotFound` | Late replies never silently dropped |
| A release overtakes the reservation | Receiver records the order as released | Later reservation refused by Inventory | Compensation order-tolerant at the receiver |
| Stale timeout after completion | Status, saga ID or generation mismatch | Discarded and counted | Timeouts never act on the wrong instance |
| Crash after commit | Redelivery, dedupe record found | Settled as duplicate | State and messages consistent |
| Old binary saves new state | Not detected; unknown members are dropped | Not built (see State versioning) | Field loss is possible in rolling upgrades |
| Handler throws | Exception from the handler | The consumer's failure policy; effect buffer discarded | No partial effects |

## Performance considerations

- One read and one conditional write per message on the saga record, plus the outbox rows it emits, all in the consumer's transaction.
- Correlation-keyed scheduling is not built for sagas, so conflicts are handled by the version check; `sinew.saga.conflicts` is the health signal.
- `SagaOptions.RecentMessageIds` keeps the last 32 message IDs per instance.

## Not built: Configuration

::: warning Not built
There is no `Sinew:Sagas:*` configuration section. The built options are properties on `SagaOptions`: `ConflictRetries` (3), `NotFoundRetryWindow` (2 minutes) and `RecentMessageIds` (32), and `MessagingHostOptions.SagaPurgeBatchSize` (500). Retention is on the saga definition.
:::

| Key (`Sinew:Sagas:*`) | Default | Notes |
|---|---|---|
| `DefaultRetention` | 7 days | Default for `[Saga(Retention)]`; should be ≥ `Dedupe:RetentionDays` |
| `ConflictRetries` | 3 | Inline retries before `ThenSchedule` |
| `NotFoundRetryWindow` | 2 min | |
| `RecentMessageIds` | 32 | Processed-message set size |
| `PurgeInterval` | 1 h | |
| `PurgeBatchSize` | 1,000 | |

## Not built: Observability

::: warning Not built
Emitted: `sinew.saga.started`, `completed`, `timeouts`, `timeout.stale`, `conflicts`, `late_messages` and `not_found`, with the tag `sinew.saga`, and a `saga {name}` span per attempt. Not built: `sinew.saga.active`. See the [metrics reference](/reference/metrics).
:::

| Metric | Type | Meaning |
|---|---|---|
| `sinew.saga.started` | Counter | Tag `sinew.saga` |
| `sinew.saga.completed` | Counter | Tag `sinew.saga` |
| `sinew.saga.timeouts` | Counter | Valid timeouts; alert on rate |
| `sinew.saga.timeout.stale` | Counter | |
| `sinew.saga.conflicts` | Counter | Version conflicts |
| `sinew.saga.late_messages` | Counter | Handled on tombstones |
| `sinew.saga.not_found` | Counter | Tags `sinew.saga`, `result`: retried, quarantined, ignored |
| `sinew.saga.active` | Gauge | Sampled count per saga type |

Each attempt of a handler is a span `saga {name}`, a child of the message's process span, with the tags `sinew.saga`, `sinew.saga.correlation_id`, `sinew.saga.trigger` (message or timeout), `sinew.attempt` and, when it ends, `sinew.saga.outcome`. Hashing the correlation ID for personal data is not built.

## Not built: Testing

::: warning Not built
Generator tests for SNW0401 and SNW0402 and the test-host calls shown here (`host.DeliverAsync`) are design intent. The built tests are in `tests/Sinew.Messaging.Tests` and the store conformance kit.
:::

- **Feature tests** use the test host: `host.DeliverAsync(new StockReserved(orderId))`, `host.Time.Advance(TimeSpan.FromMinutes(15))` fires the timeout, `host.Sent<ReleaseStock>()` asserts compensation.
- **Generator tests** check that SNW0401 and SNW0402 fire, and snapshot the generated dispatcher.
- **Store conformance:** unique start, version conflict on concurrent update (CK-S09) and tombstone retention until purge (CK-S10, built in [testing strategy](/design/testing-strategy)). Unknown-member preservation is not built.
- **Deterministic simulation** of checkout: random delivery order across the three transports, duplicate and late replies, timeouts racing replies. Invariants: no instance in two states, every authorized payment is either confirmed or voided, stock is released exactly once per cancelled order, and no stock stays reserved for a cancelled order even when `ReleaseStock` overtakes the reservation.

## Not built: the checkout process and analyzer messages

::: warning Not built
This section was moved from the saga guide. It describes a checkout saga with payment and shipping steps that the Aspire shop sample does not have (its `OrderSaga` stops at Confirmed or Cancelled), and analyzers that do not exist. The built saga is in the [sagas guide](/guide/sagas).
:::

### The checkout states

| State | Meaning | Leaves by |
|---|---|---|
| Placed | Order and `OrderPlaced` committed; 15-minute timeout started | `StockReserved` to Stock reserved; `StockReservationFailed` to Cancelled |
| Stock reserved | Inventory decremented per SKU | `PaymentAuthorized` to Confirmed; declined or timeout to Compensating |
| Payment retry | Payments is retrying the gateway with backoff (inside Payments; the saga just waits) | Retry to Stock reserved |
| Confirmed | `OrderConfirmed` published to Shipping | `OrderShipped` to Shipped |
| Compensating | `ReleaseStock` sent | `StockReleased` to Cancelled |
| Shipped | Saga complete | Terminal |
| Cancelled | `OrderCancelled` published with the reason | Terminal |

A `PaymentAuthorized` that arrives in Compensating or Cancelled triggers `VoidPayment`.

### Compensation and late replies

Compensation: payment is declined, or the 15-minute timeout passes; the saga records the reason and sends `ReleaseStock`; Inventory releases the stock and publishes `StockReleased`; the saga completes with `OrderCancelled` carrying the reason. `ReleaseStock` is idempotent at the receiver: it releases only what the order still holds and records that the order was released, so a reservation that arrives afterwards is refused rather than applied.

| Late message | Arrives in | Correct reaction |
|---|---|---|
| `PaymentAuthorized` | Compensating or Cancelled | `VoidPayment`: money is held for an order that will not ship |
| `StockReserved` | Compensating or Cancelled | `ReleaseStock` again: stock is held for a cancelled order |
| `StockReservationFailed` | Compensating | Complete with the existing reason |
| `PaymentDeclined` | Compensating | Nothing new: already compensating |

In checkout the timeout only matters until payment is confirmed. After that the saga waits for `OrderShipped`, which can take days, so `OnTimeout` returns early when the stage is `Confirmed`. A retention longer than the payment provider's authorization window keeps a late `PaymentAuthorized` reachable.

### Analyzer messages

SNW0402 would fail the build when a message the saga handles has no property named by `[Saga(CorrelateBy = "OrderId")]`:

```text
error SNW0402: CheckoutSaga.ShipmentDispatched has no 'OrderId' property.
  Add an OrderId property to ShipmentDispatched, or stop handling it in CheckoutSaga.
```

SNW0401 would fail the build when a saga handler is `async` or performs I/O:

```text
error SNW0401: CheckoutSaga.Handle(StockReserved) calls IPaymentGateway.AuthorizeAsync.
  Saga handlers must not do I/O. Send a command (for example AuthorizePayment) and
  handle its result event in the saga instead.
```

### Designed handler shapes

The design had handlers as methods on the saga class: `public void Handle(TMessage m)`, an optional `public void OnTimeout()`, an optional `public static void NotFound(TMessage m)` or `NotFound(TMessage m, SagaNotFoundContext ctx)`, and `Reply(reply)` to answer the sender of the current message (see [request/reply](/guide/messaging/request-reply), not built). The built shapes are `SagaDefinition.OnTimeout(Action<TSaga>)` and `NotFound<T>(Action<T, SagaNotFoundContext>)`.

## Open questions

- Lightweight sagas in the framework, or workflow engines only (architecture section 19); the checkout pilot decides.
- An optional single-writer mode that forwards all of a saga's inputs to one sharded, leased durable-local queue, so an instance never sees concurrent messages even across transports.
- Whether `Supersedes` should also allow an explicit state upgrader for in-place migration.
