---
title: Saga design
description: "Design of lightweight sagas: correlation, state machine, timeouts, tombstones and not-found handling, with the generator, state versioning and workflow-engine parts marked as not built."
type: design
area: messaging
verified: 0e051d9
---

# Saga design

::: info Status
Built and tested in memory and on PostgreSQL: `Saga<TState>` with effect buffering, `SagaDefinition` registration, tenant-scoped correlation, optimistic concurrency with inline retries (`SagaOptions.ConflictRetries`, 3), recent-message-ID duplicate check (32), timeouts with a generation check, completion tombstones with purge, and the not-found path with a `NotFound<T>` handler. Tested on .NET 10 and .NET 11. Not verified against a real broker. Not built: the `[Saga]` attribute and generator discovery, analyzers SNW0401 and SNW0402, `Reply`, preservation of unknown state members, state schema upgrades and `Supersedes`, the `sinew.saga.active` gauge, the single-writer mode, saga correlation as the ordering key, saga subscriptions through the consumer host, `Sinew.Workflows.*` packages and every `Sinew:Sagas:*` configuration key. Those sections are marked below. Where this page and the [lightweight sagas guide](/guide/messaging/lightweight-sagas) differ, the guide and the code win.
:::

A saga coordinates a short business process across services: it reacts to messages, keeps a small state, sends commands and compensates on failure. Sinew sagas are deliberately lightweight. Handlers are synchronous and do no I/O; the framework loads state, runs the handler, then saves state and stages outgoing messages in one transaction. Long processes belong in a workflow engine (ADR-004).

## Responsibilities

- Correlate each incoming message to one saga instance through the `CorrelateBy` property.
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

Sagas run inside the [consumer host](/design/consumer-host): a saga is a consumer handler that `SagaDefinition` registers around the user's `Saga<TState>` class (generator discovery is not built). The diagram shows the stages of the order saga in the Aspire shop. User-facing guidance is in [sagas](/guide/sagas).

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
The built shape differs. `Saga<TState>` and `SagaState` exist in `Sinew.Messaging`, and `Send`, `Publish`, `Schedule` and `Complete` buffer their effects as described. There is no `[Saga]` attribute and no `Reply`; a saga is registered with a `SagaDefinition` (name, state codec, correlation per message, handlers, timeout, retention). `SagaState.Id` and `Version` have internal setters. See the guide for the real code.
:::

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
The saga calls are part of the store transaction (`LoadSagaAsync`, `InsertSagaAsync`, `UpdateSagaAsync`), not a separate `ISagaStore`. `SagaKey` is `(Tenant, SagaType, CorrelationId)` and `SagaConflictException` signals a duplicate key or a version mismatch. Purge is `IMessageStore.PurgeSagasAsync(maxRecords)`. The signatures below are the design, not the code.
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

All calls join the ambient `IUnitOfWork`, so state, outbox rows, scheduled messages and the consumer's dedupe record commit together. The store keys records by `(tenant, saga type, correlation ID)`; the row layout is in [message store schema](/design/message-store-schema). On Cosmos DB the saga document, its outbox documents and the saga consumer's inbox documents share the logical partition `(tenant, correlation ID)`, so one transactional batch covers them. On DynamoDB they share a partition key and are written with `TransactWriteItems`.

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
The built order differs from steps 7 to 9: the saga record is written first (insert, or update with the loaded version), and only then are the effects staged, so a version conflict throws before anything else is in the transaction. The runtime reloads and re-runs up to `SagaOptions.ConflictRetries` times, then the exception reaches the consumer, which rolls back and retries the message later. `Reply` is not built.
:::

1. The consumer host begins the transaction and writes the dedupe record ([consumer host](/design/consumer-host)).
2. Compute `SagaKey` from the tenant and the correlation accessor.
3. `LoadAsync(key)`.
4. If no record exists:
   - If the message type is in `StartedBy`: create `TState` with `Id = Guid.CreateVersion7()`, `Version = 0`, set the correlation property, and if the saga declares `Timeout`, add a timeout schedule to the effect buffer.
   - Otherwise follow the [NotFound path](#notfound).
5. If the message ID is in `RecentMessageIds`: duplicate at layer 6; skip the handler and commit only the dedupe record.
6. Deserialize state (preserving unknown members, see [State versioning](#not-built-state-versioning)) and call the generated dispatcher: `Handle(TMessage)` or `OnTimeout()`.
7. Apply the effect buffer:
   - `Send`, `Publish`, `Reply`: stage outbox rows. `Reply` addresses the reply-to and correlation headers of the message being handled.
   - `Schedule`: stage scheduled rows ([scheduling](/design/scheduling)).
   - `Complete`: set `Status = Completed`, `CompletedAt = now`, `PurgeAfter = now + Retention` (`[Saga(Retention = ...)]`, default 7 days), cancel the timeout (`CancelScheduledAsync(TimeoutId)`), and stage the final event if one was given. On a record that is already `Completed`, `Complete` changes nothing.
8. Append the message ID to `RecentMessageIds` (bounded to `Sagas:RecentMessageIds`, oldest dropped).
9. `InsertAsync` (new instance) or `UpdateAsync(record, expectedVersion: loaded.Version)`; the store increments `Version`.
10. Commit, then settle.

On `SagaConflictException` the whole transaction rolls back (state, outbox rows, dedupe record). The host reloads and re-runs from step 3, up to `Sagas:ConflictRetries` times inline, then hands the message to the route's `ThenSchedule` policy. Because the handler only filled a buffer, re-running it has no side effects.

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

1. On start, when `Timeout` is declared, the framework stages an internal scheduled message `sinew.saga-timeout` (version 1) with `(saga type, correlation ID, saga ID, timeout generation)`, due at `now + Timeout`, on the saga's own durable-local route. Its `ScheduledMessageId` is stored in `TimeoutId`.
2. When it is delivered, the handler checks that the instance exists, is `Active`, has the same saga ID and the same `TimeoutGeneration`. Otherwise it is stale: committed as handled and counted in `saga.timeout.stale`.
3. A valid timeout calls `OnTimeout()`. The timeout is not rescheduled unless the handler calls `Schedule`.
4. `Complete` cancels the timeout in the same transaction. If cancellation is too late (the row was already promoted for delivery), step 2 discards it.

Custom timers use `Schedule(new CheckPaymentStatus(State.OrderId), TimeSpan.FromMinutes(5))`; they are ordinary scheduled messages correlated by their property.

### Not built: Late replies and tombstones

::: warning Not built
Built: tombstones, `PurgeAfter` from the definition retention (7 days), handling on the tombstone, and purge in the host maintenance loop (`MessagingHostOptions.SagaPurgeBatchSize`, default 500). Not built: `Sagas:DefaultRetention`, the startup warning about retention and partition drop.
:::

After `Complete`, the record stays as a tombstone until `PurgeAfter`. A late message is delivered to the handler with the tombstone's state, so the handler can react. In checkout, a `PaymentAuthorized` that arrives after a timeout or decline finds `CancelReason` set and sends `VoidPayment` instead of confirming the order.

- `[Saga(Retention = ...)]` defaults to 7 days (overridable globally with `Sagas:DefaultRetention`), equal to the default dedupe retention, so a redelivered message never outlives both its dedupe record and its tombstone.
- Startup warns if tombstone retention is shorter than dedupe retention or than the broker's redelivery horizon.
- A purge job deletes tombstones in batches (`PurgeAsync`, by partition drop where the store supports time partitioning).

### NotFound

A non-starter message that finds neither an instance nor a tombstone can mean two things: it overtook the starter (they travel on different routes), or it arrived after the tombstone was purged.

1. **Overtaken starter.** The message is first retried through the store with back-off for `Sagas:NotFoundRetryWindow` (default 2 minutes). These retries do **not** park the ordering key: the starter may be queued behind the message on the same key, and parking would block it until the window expires.
2. When the window is exhausted, or immediately when `Sagas:NotFoundRetryWindow` is zero:
   - If the saga declares `static void NotFound(TMessage m)`, it is called. Returning normally means the message is handled and settled; nothing is emitted.
   - If the saga declares `static void NotFound(TMessage m, SagaNotFoundContext ctx)`, it is called with a context whose `ctx.Send` and `ctx.Publish` stage messages in the same transaction as the consumer's dedupe record. Checkout uses it to void a `PaymentAuthorized` that arrives after retention: `ctx.Send(new VoidPayment(m.OrderId))`. Both forms are static, so they have no state and cannot create an instance.
   - Otherwise the message is quarantined with reason `SagaNotFound`.

Declaring `StartedBy` is strongly recommended. Without it, every handled message type may start an instance, and a message arriving after the purge would start a new, empty instance instead of reaching `NotFound`.

### Compensation is order-tolerant

The framework orders messages per key within one listener only. A compensating command and the action it undoes often travel on different routes: `ReleaseStock` is a command on `inventory-commands`, while the reservation it undoes is driven by `OrderPlaced` on Kafka `orders`. A release can therefore overtake the reservation. Rules the saga guide makes mandatory, because the framework cannot enforce them across routes:

- Compensating handlers are idempotent and order-tolerant at the receiver. Inventory's `ReleaseStock` handler releases whatever the order still holds and records the order as released; a reservation that arrives afterwards is refused.
- Saga handlers guard on their own state. The architecture's `CheckoutSaga` keeps a `Stage` field: a timeout after `Confirmed` is ignored, a `StockReserved` that arrives after `CancelReason` is set sends `ReleaseStock`, and `Compensate` returns early if compensation already started, so a timeout and a decline cannot both send `ReleaseStock`.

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
| Message overtakes its starter | No record, not a starter | NotFound retry window without parking | Starter not blocked |
| Message after tombstone purge | No record after the retry window | `NotFound(m, ctx)` stages compensation, or quarantine `SagaNotFound` | Late replies never silently dropped |
| `ReleaseStock` overtakes the reservation | Receiver records the order as released | Later reservation refused by Inventory | Compensation order-tolerant at the receiver |
| Stale timeout after completion | Status, saga ID or generation mismatch | Discarded and counted | Timeouts never act on the wrong instance |
| Crash after commit | Redelivery, dedupe record found | Settled as duplicate | State and messages consistent |
| Old binary saves new state | Unknown members in side bag | Written back unchanged | No field loss in rolling upgrades |
| Handler throws | Exception from `Handle` | Route's error policy; effect buffer discarded | No partial effects |

## Performance considerations

- One read and one conditional write per message on the saga record, plus the outbox rows it emits, all in the consumer's transaction.
- Correlation-keyed scheduling keeps conflicts rare; the conflict retry count is a health signal.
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
| `sinew.saga.started` | Counter | Tag `saga` |
| `sinew.saga.completed` | Counter | Tag `saga`, `outcome` (from final event type) |
| `sinew.saga.timeouts` | Counter | Valid timeouts; alert on rate |
| `sinew.saga.timeout.stale` | Counter | |
| `sinew.saga.conflicts` | Counter | Version conflicts |
| `sinew.saga.late_messages` | Counter | Handled on tombstones |
| `sinew.saga.not_found` | Counter | Tag `result`: retried, quarantined, ignored |
| `sinew.saga.active` | Gauge | Sampled count per saga type |

Each handler invocation is a span `saga {type}.{message}` with the saga ID and correlation ID as attributes (correlation is hashed when it is classified as personal data).

## Not built: Testing

::: warning Not built
Generator tests for SNW0401 and SNW0402 and the test-host calls shown here (`host.DeliverAsync`) are design intent. The built tests are in `tests/Sinew.Messaging.Tests` and the store conformance kit.
:::

- **Feature tests** use the test host: `host.DeliverAsync(new StockReserved(orderId))`, `host.Time.Advance(TimeSpan.FromMinutes(15))` fires the timeout, `host.Sent<ReleaseStock>()` asserts compensation.
- **Generator tests** check that SNW0401 and SNW0402 fire, and snapshot the generated dispatcher.
- **Store conformance:** concurrent update conflict, unique start, tombstone retention, unknown-member preservation (cases CK-S09 and CK-S10 in [testing strategy](/design/testing-strategy)).
- **Deterministic simulation** of checkout: random delivery order across the three transports, duplicate and late replies, timeouts racing replies. Invariants: no instance in two states, every authorized payment is either confirmed or voided, stock is released exactly once per cancelled order, and no stock stays reserved for a cancelled order even when `ReleaseStock` overtakes the reservation.

## Open questions

- Lightweight sagas in the framework, or workflow engines only (architecture section 19); the checkout pilot decides.
- An optional single-writer mode that forwards all of a saga's inputs to one sharded, leased durable-local queue, so an instance never sees concurrent messages even across transports.
- Whether `Supersedes` should also allow an explicit state upgrader for in-place migration.
