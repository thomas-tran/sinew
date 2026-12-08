---
title: "Dispatcher and pipeline design"
description: "The design of the generated dispatch pipeline: stages, order, failures and the unit of work target."
type: design
area: dispatch
verified: af13b92
---

# Dispatcher and pipeline design

::: warning Status: design target, partly built
Built: telemetry, admission, access, validation, resource authorization, behaviors, before, after and finally hooks, events and streams (see [handlers](/guide/handlers/) and [middleware](/guide/handlers/middleware)). Not built: the unit of work (`[Transactional]`), after-commit hooks, exception handlers and actions, the rate limit stage, and time-partitioned idempotency receipts as described below. The shipped message store keeps receipts as described in [message store schema](/design/message-store-schema) and [idempotency receipts](/guide/durability/idempotency-receipts); where this page disagrees, the code and that page win. This page has not yet been rewritten against the code.
:::


The dispatcher runs every message through one fixed, generated pipeline: telemetry, admission, access, rate limit, validation, resource authorization, behaviors, unit of work and handler. This page defines the stage contracts, the zero-allocation continuation, the unit-of-work algorithm with idempotency reservation, hook and exception semantics, local event publishing, and cancellation.

## Responsibilities

- Implement `IDispatcher` for local commands, queries, events and streams, and for staging integration events and remote commands into the outbox.
- Run the stages in a fixed order that developers cannot reorder; behaviors go only in the behavior slot.
- Return expected failures (shed, denied, invalid, not found, conflict) as values from `TrySendAsync`, and as exceptions from `SendAsync`.
- Own the unit of work for transactional routes: idempotency reservation, hooks, commit order and after-commit work.
- Propagate caller and deadline to nested dispatch; never propagate a deadline into a durable message.

## Non-goals

- Retries, scheduling and quarantine of messages. Those are the [consumer host](/design/consumer-host)'s error actions; the dispatcher reports the failure.
- Admission algorithms. The admission stage's limiter and shedding policy are specified in [admission control](/design/admission-control); this page only fixes where it runs.
- Policy semantics. The access guard's evaluation and caching are in [caller identity and access](/design/caller-identity-and-access).

## Context

The dispatcher core sits between the entry adapters and the handlers (see the [component architecture](/design/#component-map)). The diagram shows `PlaceOrder` of the Aspire shop passing through it on an idempotent HTTP route: the executor opens the store transaction and the handler's order row and `OrderPlaced` outbox row commit with the receipt. The unit of work that would open the transaction for you on any route is not built.

![Sequence of one idempotent POST /orders: the endpoint claims a receipt, the dispatcher runs PlaceOrder, the handler inserts the order and stages OrderPlaced in the outbox, and the endpoint completes the receipt and commits once.](/diagrams/02a-request-transaction-sequence.svg)

<DiagramInteractive name="02a-request-transaction-sequence" />

**Reading the diagram.** Read it top to bottom. Each column is a participant; each arrow is one call or message, numbered to match the list below. Thick arrows are the main steps; the arrows that point back to the caller are results. The one thing to take away: the receipt, the order row and the outbox row (steps 2, 5, 6 and 8) are one store transaction, so a request that fails before step 8 leaves nothing behind, and the relay never sees the outbox row early.

1. **Client to Endpoint.** `POST /orders` with an `Idempotency-Key` header. Nothing is committed. A missing key, or a body that does not bind, returns a problem response.
2. **Endpoint to message store.** The idempotent executor begins a store transaction and claims the receipt for the key. Not committed yet. A repeat of a committed key and body returns the stored response and the remaining steps do not run; the same key with another body, or a key still running, returns 409.
3. **Endpoint to Dispatcher.** `SendAsync(PlaceOrder)` with the caller context. The transaction is current for the scope.
4. **Dispatcher to Handler.** Admission, access (policy `Orders.Place`, `User` callers) and validation run, then the handler. A denied, shed or invalid dispatch returns a problem: the executor declines, nothing commits and the key stays free.
5. **Handler to message store.** The handler inserts the order row on the transaction's connection.
6. **Handler to message store.** `PublishAsync(OrderPlaced)` stages an outbox row in the same transaction.
7. **Handler to Endpoint.** The `OrderReceipt` returns through the dispatcher.
8. **Endpoint to message store.** The executor completes the receipt with the response and commits. This is the atomic point: receipt, order and outbox row become visible together.
9. **Endpoint to Client.** `200` with the order ID. A retry of the same request now gets this stored response.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Client, Endpoint | Nothing | Key or body problem |
| 2 | Endpoint, store | Nothing yet | Duplicate in progress, key reused for another request |
| 3 to 4 | Endpoint, Dispatcher, Handler | Nothing yet | Denied, shed, invalid |
| 5 to 6 | Handler, store | Nothing yet | Database error: roll back |
| 8 | Endpoint, store | Receipt, order, outbox row | Commit failure: nothing applies |

The code that implements each route's pipeline is emitted by the [source generator](/design/source-generator); the core library supplies the stage services and the `IDispatcher` implementation that finds a route's invoker.

## Data structures

### Dispatch scope

```csharp
// Scoped (one per DI scope). Created by DI, not per call.
internal sealed class DispatchScope
{
    public IServiceProvider Services { get; }
    public ICallerContext Caller => _accessor.Current;           // set by the entry adapter
    public HostRouteTable Routes { get; }                        // per-host enabled routes and options
    public UnitOfWorkState? UnitOfWork { get; set; }             // non-null while a transaction is open
    public int Depth { get; set; }                               // nested dispatch depth
    public object?[] Slots { get; }                              // scoped behaviors cached by generated ordinal
    internal CancellationTokenSource RentTimeoutSource();       // pooled; TryReset on return
}
```

### Outcome and failure

```csharp
// Internal result of stages 2–6 and of the unit of work. A struct, so success allocates nothing.
internal readonly struct Outcome<TResult>
{
    public FailureKind? Failure { get; }          // null on success
    public TResult? Value { get; }
    public ProblemSeed Problem { get; }           // code + detail; ProblemDetails built lazily
}

// Thrown by SendAsync for expected failures. One type, so callers catch one thing.
public sealed class DispatchFailedException : Exception
{
    public FailureKind Kind { get; }              // Shed, Denied, Invalid, NotFound, Conflict, Error
    public ProblemDetails Problem { get; }
}
```

`DispatchResult<T>` (public, from `TrySendAsync`) wraps the same fields; `Problem` is materialized on first access, so a deny that the endpoint maps to 403 without reading the detail never allocates a `ProblemDetails`.

### Continuation

`Next<TMessage, TResult>` is a struct, not a delegate:

```csharp
public readonly struct Next<TMessage, TResult>
{
    private readonly IPipeline<TMessage, TResult> _pipeline;    // the route's generated singleton
    private readonly DispatchScope _scope;                      // already exists for the DI scope
    private readonly int _stage;                                // index of the next stage

    public ValueTask<TResult> InvokeAsync(TMessage message, CancellationToken ct)
        => _pipeline.InvokeStage(_stage, message, _scope, ct);
}

public interface IPipeline<TMessage, TResult>
{
    ValueTask<TResult> InvokeStage(int stage, TMessage message, DispatchScope scope, CancellationToken ct);
}
```

A behavior therefore calls `next.InvokeAsync(message, ct)`. The struct is three fields wide, passed by value, and refers only to objects that already exist (the route singleton and the scope), so creating it allocates nothing.

## Algorithms

### Stage order

| # | Stage | Responsibility | Expected failure | Present when |
|---|---|---|---|---|
| 1 | Telemetry | Start an `Activity` and record duration | — | A listener is attached (checked with `HasListeners()` and the route's sampling decision) |
| 2 | Admission | Reject expired deadlines; adaptive concurrency limit; priority shedding | `Shed` | Always (deadline check); limiter when `Admission:Enabled` |
| 3 | Access guard | Internal: caller present. Protected: caller kind in `Callers`, then policy | `Denied` | Always |
| 4 | Rate limit | `System.Threading.RateLimiting` partitioned by user, tenant or route | `Shed` (429) | `[RateLimit]` on the route |
| 5 | Validation | `IValidator<TMessage>` and attribute validation through the adapter | `Invalid` | A validator or validation attributes exist |
| 6 | Resource authorization | `IResourceAuthorizer<TMessage>` | `Denied` or `NotFound` | An authorizer exists |
| 7 | Behaviors | `IBehavior<TMessage, TResult>` in woven order | Behavior-defined | Any behavior matches |
| 8 | Unit of work | Transaction, idempotency reservation, hooks, staging, commit | `Conflict`, hook results | Transactional route, or hooks present |
| 9 | Handler | `HandleAsync` in the caller's DI scope | Exceptions | Always |

Stages 1–6 return `Outcome<T>` and never throw for expected failures. Stage 7 onwards runs inside the behavior chain, whose continuation returns `TResult`: a conflict or hook failure detected there crosses the behaviors as an internal `DispatchFailedException`, caught at the invoker boundary. Routes with no behaviors (the common case for HTTP bindings) pass those outcomes up without throwing.

### Generated pipeline (illustrative)

```csharp
// <auto-generated/> Routes/Shop.Orders.PlaceOrder.g.cs (simplified)
internal sealed class PlaceOrder_Route : IPipeline<PlaceOrder, OrderReceipt>, IRouteInvoker<OrderReceipt>
{
    public static readonly PlaceOrder_Route Instance = new();
    private static readonly RouteDescriptor D = RouteDescriptor.Create(
        id: "Shop.Orders.PlaceOrder", priority: Priority.Critical, policy: "Orders.Place",
        callers: CallerKinds.User | CallerKinds.Service, rateLimit: "per-user", transactional: true,
        idempotentWindow: TimeSpan.FromHours(24));

    public async ValueTask<Outcome<OrderReceipt>> RunAsync(PlaceOrder m, DispatchScope s, CancellationToken ct)
    {
        using var activity = s.Telemetry.Start(D);                                  // default struct when no listener
        if (!s.Admission.TryEnter(D, s.Caller, out var permit, out var shed)) return shed;
        using (permit)
        {
            if (!s.Access.TryAuthorizeCached(D, s.Caller, out var decision))
                decision = await s.Access.AuthorizeAsync(D, s.Caller, ct);         // cache miss only
            if (!decision.Allowed) return decision.ToOutcome<OrderReceipt>();
            if (!s.RateLimits.TryAcquire(D, s.Caller, out var limited)) return limited;

            var validation = await s.Get<PlaceOrderValidator>(0).ValidateAsync(m, ct);
            if (!validation.IsValid) return Outcome<OrderReceipt>.Invalid(validation);

            return Outcome<OrderReceipt>.Success(await InvokeStage(0, m, s, ct));   // DispatchFailedException caught by caller
        }
    }

    public ValueTask<OrderReceipt> InvokeStage(int stage, PlaceOrder m, DispatchScope s, CancellationToken ct) => stage switch
    {
        0 => s.Get<Timing<PlaceOrder, OrderReceipt>>(1).HandleAsync(m, new(this, s, 1), ct),
        1 => s.Get<TenantAudit<PlaceOrder, OrderReceipt>>(2).HandleAsync(m, new(this, s, 2), ct),
        _ => s.UnitOfWorkStage.RunAsync(D, m, s, static (msg, sc, c) => sc.Get<PlaceOrderHandler>(3).HandleAsync(msg, c), ct),
    };
}
```

- `s.Get<T>(ordinal)` returns a singleton directly, or a scoped instance from the scope's slot array after the first resolution, so a request that dispatches several times pays the DI lookup once.
- The handler lambda is `static` and captures nothing, so it is cached by the compiler.
- An `async ValueTask<T>` method that completes synchronously does not allocate its state machine, which is why the synchronous path is allocation-free.

### Send and TrySend

| Call | Expected failure (`Shed`, `Denied`, `Invalid`, `NotFound`, `Conflict`) | Exception from handler or behavior | Caller cancellation |
|---|---|---|---|
| `SendAsync` | Throws `DispatchFailedException` with `Kind` and `Problem` | Propagates unchanged | `OperationCanceledException` |
| `TrySendAsync` | Returns `DispatchResult<T>` with `Failure` | Returns `FailureKind.Error` with a 500 problem; the exception is recorded on the activity and logged | `OperationCanceledException` (never mapped) |
| `SendAsync(object)` | As `SendAsync`; unknown type gives `NotFound` | As `SendAsync` | As `SendAsync` |

Endpoint bindings and MCP tools always use `TrySendAsync`.

### Nested dispatch

A handler that injects `IDispatcher` and calls it dispatches **nested**: same DI scope, same `DispatchScope`, depth plus one.

1. **Depth.** Above `Dispatch:MaxNestingDepth` (16) the call fails with `Error`, which stops accidental recursion before a stack overflow.
2. **Caller.** Inherited unchanged. The only way to change it is `AsSystem(reason)` or `ForTenant(id)`, which return a dispatcher bound to a new context and are audited ([caller identity and access](/design/caller-identity-and-access)).
3. **Admission.** Deadline check only. Nested calls take no concurrency permit and no rate-limit token: the outer call already holds a permit, and making the inner call wait for another could deadlock a saturated route.
4. **Access, validation, resource authorization and behaviors** run for the nested route as for any other.
5. **Unit of work.** If a transaction is open, a nested transactional route joins it. On stores with savepoints the nested stage takes a savepoint (`UnitOfWork:NestedSavepoints`, default `true`), releases it on success and rolls back to it on failure, discarding messages the nested call staged. The outer handler can then catch the failure and continue. Without an open transaction, a transactional nested route opens and commits its own.
6. **Idempotency.** Nested calls never reserve receipts; only the entry call carries a client key.
7. **Telemetry.** A child activity when the route is sampled.

### Unit of work

The stage runs for transactional routes and for any route with hooks. For a non-transactional route the transaction steps are skipped and the order of the rest is unchanged.

```text
UnitOfWorkStage.RunAsync(route, message, scope, handler, ct):
 1  if scope.UnitOfWork is open: join (nested rules above)
    else: begin transaction on the route's store (per tenant via the store factory)
 2  if route.Idempotent and entry carries a client key:
        r = Reserve(tenant, caller, route, key, requestHash)         # see state machine below
        if r is Completed(sameHash): return stored result             # no hooks, no handler
        if r is Completed(otherHash) or WaitTimedOut: fail Conflict
 3  for each before hook in order:
        h = BeforeAsync(message, ct)
        Stop(result)          -> result is the response; go to 6 with it
        NotFound/Invalid/Forbidden -> rollback; fail with that kind
 4  result = handler(message, ct)                                    # in the caller's DI scope
    stage messages returned by a pure handler (Handled<T>) in declaration order
 5  for each after hook in order: AfterAsync(message, result, ct)
 6  flush, inside the transaction, in this order:
      a. saga state (optimistic version check)
      b. business changes (enlisted DbContexts: SaveChangesAsync(acceptAllChangesOnSuccess: false))
      c. outbox rows (multi-row insert; binary COPY above Store:Outbox:CopyThreshold rows on PostgreSQL)
         and NOTIFY per touched shard on PostgreSQL
      d. idempotency receipt: Completed(requestHash, result)
      e. consumer dedupe record merge (offset checkpoint), when the dispatch came from the consumer host
 7  commit with CancellationToken.None
 8  accept DbContext changes; signal local relay workers for touched shards; eager-send unkeyed rows
 9  after-commit hooks (failures logged, never rethrown)
10  finally hooks (always; see below)
```

**Why this flush order.** Atomicity does not depend on statement order inside a transaction, but lock hold time does. The receipt row and, above all, the shared per-partition checkpoint row are the most contended rows, so they are written last, just before commit. Business rows and outbox inserts touch rows no other transaction holds.

**Commit is not cancellable.** Once step 7 starts, cancellation is ignored and only the database command timeout applies. Cancelling a commit in flight leaves the caller unsure whether it happened; the idempotency receipt (HTTP) or dedupe record (messages) makes a retry safe either way.

**Commit failure.** Serialization failures and deadlocks are not retried by the dispatcher by default (`UnitOfWork:RetryOnSerializationFailure`, `false`), because the handler may already have called an external system. HTTP callers retry with the same idempotency key; message routes use the consumer's error actions.

### Idempotency reservation

Logical states of a receipt key `(tenant, caller, route, client key)`:

```mermaid
stateDiagram-v2
    [*] --> Absent
    Absent --> InProgress: first request reserves
    InProgress --> Completed: business transaction commits
    InProgress --> Absent: transaction rolls back or lease expires
    Completed --> Absent: window expires
```

| Store | In progress is | Concurrent duplicate | Completed is written |
|---|---|---|---|
| PostgreSQL, SQL Server | A transaction-scoped lock on the key hash, held by the first request's open transaction (`pg_advisory_xact_lock`, `sp_getapplock` with `@LockOwner = 'Transaction'`) | Blocks on the same lock for up to `Idempotency:ConcurrentWait` (10 s), then probes again; after timeout, `Conflict` with `Retry-After: 1` | Inserted in step 6d, in the same transaction as the business rows |
| Cosmos DB, DynamoDB | A committed receipt item in state `InProgress` with an owner token and `leaseUntil`, written by a conditional create before the handler runs | Polls with backoff until `Completed`, lease expiry or `ConcurrentWait` | A conditional replace (`owner token` matches) inside the same transactional batch or `TransactWriteItems` as the business items |

Reservation on relational stores, in one round trip:

```sql
-- PostgreSQL
SELECT pg_advisory_xact_lock(@keyHash);            -- waits; lock_timeout = ConcurrentWait
SELECT request_hash, status_code, result, content_type
FROM sinew.idempotency_receipt
WHERE tenant_id = @tenant AND caller_id = @caller AND route_id = @route AND client_key = @key
  AND expires_bucket >= @todayBucket AND expires_at > now();
```

- The lock serializes all requests with the same key across instances. A second request blocks until the first commits (then it finds the completed receipt) or rolls back (then it finds nothing and runs).
- `@keyHash` is a 64-bit hash of the full key. A hash collision only makes two unrelated requests wait for each other; correctness comes from the probe, which compares the full key.
- Receipts are time-partitioned by expiry day ([message store schema](/design/message-store-schema)). A unique index cannot span partitions, which is why the lock, not the index, enforces one execution per key.
- The request hash is SHA-256 over the canonical serialized message (the bound contract, not the raw HTTP body), so whitespace or property order in the body does not cause false conflicts.
- Results up to `Idempotency:MaxStoredResultBytes` (256 KiB) are stored with their status code and replayed byte for byte. A larger result is stored as a hash only, and a duplicate gets `Conflict` with detail `result-not-replayable`.
- A fallback result produced by an exception handler (below) is not stored: the transaction rolled back, so a retry runs the handler again.

On NoSQL stores the in-progress lease guards against crashes: if the first request dies, another may take over after `leaseUntil`. The first request's late completion then fails its owner-token condition, and because completion is in the same transactional batch as its business writes, those writes fail too. One execution's effects commit, never two.

### Hooks and the transaction

| Hook | Runs | Inside the transaction | Failure effect |
|---|---|---|---|
| Before (`IBeforeHandler<T>`) | After reservation, before the handler | Yes | `Stop` returns the given result and commits; `NotFound`, `Invalid`, `Forbidden` roll back and return that failure; an exception rolls back |
| After (`IAfterHandler<T, R>`) | After the handler, before flush | Yes | Exception rolls back |
| After commit (`IAfterCommit<T, R>`) | After commit and relay hand-off | No | Logged and counted (`sinew.hook.after_commit.failures`); never rethrown; SNW0403 rejects writes through `IUnitOfWork` |
| Finally (`IFinallyHandler<T>`) | Always, last, with the exception or `null` | No | Logged; never masks the original exception |

Before hooks run after the reservation on purpose: a retried `CancelOrder` that already succeeded must get its stored result, not a fresh "order already cancelled" from the hook.

### Exception handlers and actions

Exception handlers and actions wrap the unit of work and handler, inside the behaviors. Behaviors therefore see a fallback result as a normal return.

1. An exception escapes the handler, a hook or the flush. The transaction is rolled back first.
2. If the exception is `OperationCanceledException` and the caller's token is cancelled, skip to step 5: cancellation never produces a fallback.
3. **Actions.** Every `IExceptionAction<TMessage, TException>` whose `TException` matches runs, in woven order. An action that throws is logged; it never replaces the original exception.
4. **Handlers.** Matching `IExceptionHandler<TMessage, TResult, TException>` instances are tried from the most specific exception type to the least (by inheritance depth), then in woven order. The first `ExceptionHandling<T>.Handled(result)` ends the search and its result is returned. `Rethrow` moves to the next handler.
5. Finally hooks run, then the exception (or fallback) leaves the stage.

On a message route a handled exception means the message was processed successfully; an unhandled one goes to the consumer host's error actions.

### Local event publishing

`PublishAsync<TEvent>` where `TEvent : IEvent` (not an integration event) runs local handlers inline through the route's publish strategy.

| Strategy | Scope and transaction | Order | Failure |
|---|---|---|---|
| `Sequential` (default; change with `o.Events.DefaultPublishStrategy`) | Caller's scope and transaction | Deterministic (generated order: fully qualified handler name) | First exception stops the loop and propagates |
| `Parallel` | Each handler in a child DI scope with the caller context copied; no ambient transaction | Concurrent; all run to completion | `AggregateException` with every failure |
| Custom `IEventPublisher` | As the publisher decides; receives `EventHandlerExecutor` items | Publisher-defined | Publisher-defined |

- Inside an open unit of work, `Parallel` is executed as `Sequential`, because parallel handlers cannot share the caller's `DbContext` and transaction safely. The manifest records the downgrade and the host logs it once at startup.
- The executor list passed to a custom publisher is built per publish and allocates; the built-in strategies do not.
- `PublishAsync` of an `IIntegrationEvent` never runs handlers inline. It stages an outbox row. Handlers of that event in the same service consume it as independent consumers through the durable-local transport, each with its own dedupe record, retries and quarantine.

### Staging integration events and remote commands

::: info Built today
Step 4 exists for integration events published through `PublishAsync`: the transaction is the one the application makes current with `StoreTransactionAccessor.Use`, not a unit of work, and with none current the event is written in its own transaction. Steps 1, 3 and 5, `PublishToTopicAsync` and remote commands are not built. See [ADR M1](/adr/M1-dispatcher-to-outbox).
:::

1. Serialize once into a pooled `IBufferWriter<byte>` with the contract's `JsonTypeInfo` (or the route's codec), apply `[Encrypted]`, and hash the stored bytes ([envelope and codecs](/design/envelope-and-codecs)).
2. Assign the message ID with `Guid.CreateVersion7()`. It is never regenerated.
3. Resolve route, topic (template values, or the runtime topic checked against declared patterns), ordering key, tenant and shard.
4. Inside a unit of work: add the row to the pending batch flushed in step 6c. Outside one: write it immediately in its own short transaction, so it is durable when `PublishAsync` returns. SNW0202 flags this "durable but not atomic" case.
5. `[Delivery(BestEffort)]`: no outbox; the message is handed to the transport sender after the current transaction commits (or immediately outside one), and failures are counted, not retried.

### Cancellation and deadlines

- The effective token combines the caller's `ct`, `CallerContext.Deadline` and the route's `[Timeout]`. A timeout source is rented from the scope's pool only when a deadline or timeout applies, so the plain path allocates nothing.
- Admission rejects a call whose deadline has passed with `Shed`.
- Nested dispatch inherits the remaining deadline through the inherited caller context.
- A deadline or timeout that fires during execution surfaces as `Error` with status 504 from `TrySendAsync`. On a message route, a `[Timeout]` counts as a transient failure.
- Durable messages never inherit the deadline ([ADR-005](/design/#architecture-decision-records)): staging copies tenant, correlation and causation, never the deadline. Consumer dispatch has no deadline, only `[Timeout]`.
- Commit ignores cancellation (see above).

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Handler throws before commit | Exception in stage 9 | Rollback; exception actions and handlers; finally hooks | Business rows, receipt and outbox rows commit together or not at all |
| Two requests with one idempotency key, concurrently | Second blocks on the key lock (or sees `InProgress`) | Returns the first result after commit; runs after rollback; `Conflict` after `ConcurrentWait` | One execution per key per window |
| Same key, different body | Probe compares request hash | `Conflict` (409) | A key never yields two different effects |
| Process dies after commit, before response | Client retries with the same key | Stored result replayed | Retried requests are not re-executed |
| Process dies holding a NoSQL in-progress lease | `leaseUntil` passes | Next request takes over with a new owner token | The late owner's completion and business writes fail together |
| Connection lost during commit | Exception from commit | Outcome unknown to the caller; caller retries with the key | Receipt makes the retry safe |
| After-commit hook fails | Exception in step 9 | Logged and counted | Committed work is never rolled back by an after-commit hook |
| Nested call recursion | Depth counter | `Error` at `MaxNestingDepth` | No stack overflow from dispatch |
| Nested transactional call fails and the outer handler catches it | Savepoint rollback | Nested writes and staged messages discarded; outer continues | Outer transaction stays usable |
| Saturated route with nested calls | Nested calls skip the limiter | No self-deadlock | Admission bounds only entry calls |
| Caller cancels during commit | Ignored after commit starts | Commit completes or fails on its own | No ambiguous cancellation of a committed transaction |

## Performance considerations

| Path | Design target (to validate) |
|---|---|
| Local, warmed, internal route, no behaviors | ≤ 50 ns added mean versus a direct DI-resolved call; 0 B allocated |
| Local, three behaviors, synchronous completion | ≤ 120 ns added; 0 B allocated |
| Protected route, allow and deny | Within 10% of the fastest alternative with the same policy; deny through `TrySendAsync` throws nothing and allocates no `ProblemDetails` unless read |
| Idempotent transactional route | One extra database round trip (lock and probe) over hand-written code; receipt and outbox rows ride in the commit batch |
| Non-idempotent transactional route | No extra round trip: outbox rows are batched with `SaveChanges` |

How the targets are met:
- Generated straight-line stages; omitted stages cost nothing.
- Telemetry checks `HasListeners()` and the route's sampling decision before creating anything; metric tags use `TagList` (no allocation up to eight tags).
- Logging uses `LoggerMessage` source generation and is gated by `IsEnabled`.
- `Next` is a struct; behaviors and handlers are resolved through generated factories and cached per scope.
- Policy decisions are cached; internal routes only check that a caller is present.
- Serialization uses pooled buffers and happens once per message.

## Configuration

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `Dispatch:MaxNestingDepth` | `16` | Maximum nested dispatch depth |
| `Events:DefaultPublishStrategy` (code: `o.Events.DefaultPublishStrategy`) | `Sequential` | Strategy for local events without `[PublishStrategy]` |
| `Idempotency:DefaultWindow` | `24:00:00` | Receipt lifetime when `[Idempotent]` sets none |
| `Idempotency:MaxWindow` | `7.00:00:00` | Upper bound for any route's window; bounds how many receipt partitions a probe touches |
| `Idempotency:ConcurrentWait` | `00:00:10` | How long a concurrent duplicate waits for the first request |
| `Idempotency:MaxStoredResultBytes` | `262144` | Largest result replayed byte for byte |
| `UnitOfWork:NestedSavepoints` | `true` | Savepoint per nested transactional dispatch where supported |
| `UnitOfWork:RetryOnSerializationFailure` | `false` | Retry the whole unit of work on serialization failure or deadlock |
| `Store:Outbox:CopyThreshold` | `64` | Rows per flush above which PostgreSQL uses binary `COPY` |
| `Telemetry:SampleRatio` | `0.1` | Default trace sampling ratio per route |

## Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.dispatch.duration` | Histogram (s) | `route`, `outcome` (`success`, `shed`, `denied`, `invalid`, `not_found`, `conflict`, `error`) |
| `sinew.dispatch.active` | UpDownCounter | `route` |
| `sinew.idempotency.hits` (`sinew.result` = `replayed` or `waited`) | Counter | `route` |
| `sinew.idempotency.hits` (`sinew.result` = `conflict`) | Counter | `route`, `reason` (`hash_mismatch`, `wait_timeout`, `not_replayable`) |
| `sinew.idempotency.wait` | Histogram (s) | `route` |
| `sinew.uow.commit.duration` | Histogram (s) | `store` |
| `sinew.outbox.staged` | Counter | `route`, `destination` |
| `sinew.hook.after_commit.failures` | Counter | `route`, `hook` |

Traces: one `dispatch {route}` span per sampled call (kind `Internal`), with `sinew.route`, `sinew.caller.kind`, `sinew.outcome` and, on failure, an exception event. Staging adds a `publish {destination}` span following the OpenTelemetry messaging conventions, and its context is written to the outbox row so the relay continues the trace. The canonical metric list is in [metrics](/reference/metrics).

## Testing

- **Unit:** generated pipelines for routes with every combination of stages, run against fake stage services; assert stage order from a recorded trace.
- **Allocation gates:** BenchmarkDotNet with the memory diagnoser on both targets for the paths in the table above; a non-zero allocation on the synchronous paths fails CI.
- **Idempotency concurrency:** the conformance kit fires N concurrent requests with one key against each store and asserts one handler execution, N−1 replayed results, and `Conflict` for a changed body.
- **Crash points:** fault injection before commit, during commit and after commit, then a retry with the same key; assert one effect.
- **Hooks and exceptions:** table-driven tests for every hook result, exception handler ordering, actions that throw, and cancellation bypass.
- **Deterministic simulation:** reservation, NoSQL lease takeover and late completion are modelled in the simulator described in [testing strategy](/design/testing-strategy).

## Open questions

- `SendAsync` that throws plus `TrySendAsync`, or results only (architecture section 19).
- Whether `DispatchResult<T>` should expose the caught exception for `FailureKind.Error`.
- Whether to retry serialization failures automatically for routes whose handlers are declared free of external side effects.

## Related

- [Source generator](/design/source-generator)
- [Caller identity and access](/design/caller-identity-and-access)
- [Admission control](/design/admission-control)
- [Middleware](/guide/handlers/middleware)
- [Idempotency](/guide/durability/idempotency)
- [Local events](/guide/handlers/events)
