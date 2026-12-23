---
title: "Dispatcher and pipeline design"
description: "How the generated dispatch pipeline works: the stages and their order, failures as values, nested dispatch, events, idempotent HTTP requests, and the unit of work that is not built."
type: design
area: dispatch
verified: 5457b84
---

# Dispatcher and pipeline design

::: warning Status: partly built
Built: telemetry (an activity and the `sinew.dispatch.duration` histogram), admission (nesting depth and caller deadline), the access guard, validation, resource authorization, behaviors, before, after and finally hooks, local events with the sequential and parallel strategies, streams, and the staging of integration events through `PublishAsync`. The HTTP idempotency receipt is built too, in `IdempotentExecutor`, on the PostgreSQL and in-memory stores. Tested on .NET 10 and .NET 11. Verified against: unit tests, the in-memory store and PostgreSQL 17.6.

Not built: the unit of work (`[Transactional]`), after-commit hooks, exception handlers and actions, the rate limit stage, `AsSystem` and `ForTenant`, `[Timeout]`, remote commands and `PublishToTopicAsync`, and the receipt design in the sections marked "not built" (advisory locks, time-partitioned receipts, NoSQL leases). Those sections are the design record. They were not verified against the code. Where this page and the guides ([handlers](/guide/handlers/), [middleware](/guide/handlers/middleware), [idempotency receipts](/guide/durability/idempotency-receipts)) differ, the guides and the code win. Decision records: [ADR S2](/adr/S2-struct-next-pipeline), [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

The dispatcher runs every message through one fixed, generated pipeline. Built today: telemetry, admission, access, validation, resource authorization, behaviors, hooks and the handler. The design adds a rate limit stage and a unit of work between the behaviors and the handler. This page defines the stage contracts, the allocation-free continuation, how failures and nested dispatch work, local event publishing and cancellation, and records the unit-of-work design that is not built.

## Responsibilities

- Implement `IDispatcher` for local commands, queries, events and streams, and stage integration events into the outbox.
- Run the stages in a fixed order that developers cannot reorder. Behaviors go only in the behavior slot.
- Return expected failures (shed, denied, invalid, not found, conflict) as values from `TrySendAsync`, and as `DispatchFailedException` from `SendAsync`.
- Propagate the caller and the caller's deadline to nested dispatch.
- Design only: own the unit of work for transactional routes (idempotency reservation, hooks, commit order and after-commit work).

## Non-goals

- Retries, scheduling and quarantine of messages. Those are the [consumer host](/design/consumer-host)'s error actions. The dispatcher reports the failure.
- Admission algorithms beyond the two checks that exist. The adaptive limiter and shedding policy are design intent in [admission control](/design/admission-control). This page only fixes where admission runs.
- Policy semantics. The access guard's evaluation is in [caller identity and access](/design/caller-identity-and-access).

## Context

The dispatcher core sits between the entry adapters and the handlers (see the [component architecture](/design/#component-map)). The diagram shows `PlaceOrder` of the Aspire shop passing through it on an idempotent HTTP route. The idempotent executor opens the store transaction, and the handler's order row and `OrderPlaced` outbox row commit with the receipt. The unit of work that would open the transaction for you on any route is not built.

![Sequence of one idempotent POST /orders: the endpoint claims a receipt, the dispatcher runs PlaceOrder, the handler inserts the order and stages OrderPlaced in the outbox, and the endpoint completes the receipt and commits once.](/diagrams/02a-request-transaction-sequence.svg)

<DiagramInteractive name="02a-request-transaction-sequence" />

**Reading the diagram.** Read it top to bottom. Each column is a participant. Each arrow is one call or message, numbered to match the list below. Thick arrows are the main steps. The arrows that point back to the caller are results. The one thing to take away: the receipt, the order row and the outbox row (steps 2, 5, 6 and 8) are one store transaction, so a request that fails before step 8 leaves nothing behind, and the relay never sees the outbox row early. The diagram does not show the replay path, which step 2 describes.

1. **Client to Endpoint.** `POST /orders` with an `Idempotency-Key` header. Nothing is committed. A missing key (when the route requires one), a malformed key or a body that does not bind returns a problem response.
2. **Endpoint to message store.** `IdempotentExecutor` begins a store transaction and claims the receipt for the key. Not committed yet. A repeat of a committed key and body does not run the remaining steps. The endpoint runs the route's access check (`IAccessCheck`) and, if it passes, returns the stored response with an `Idempotent-Replayed: true` header. If the check denies the caller, the caller gets the denial and not the stored response. The same key with another body returns 409. If the first request with the key is still running, the duplicate waits up to `IdempotencyOptions.ConcurrentWait` (10 s), then gets 409 with `Retry-After: 1`.
3. **Endpoint to Dispatcher.** `TrySendAsync(PlaceOrder)` with the caller context. The transaction is current for the scope through `StoreTransactionAccessor.Use`.
4. **Dispatcher to Handler.** Admission, access (policy `Orders.Place`, `User` callers) and validation run, then the handler. A denied, shed or invalid dispatch returns a problem. The executor declines, nothing commits and the key stays free.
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

The source generator emits the code of each route's pipeline ([source generator](/design/source-generator)). The core library supplies the `Route<TMessage, TResult>` base class that runs the fixed stages, and the `IDispatcher` implementation that finds a route by the message's runtime type.

## Data structures

### Dispatch scope

`DispatchScope` is one object per DI scope, created by the dispatcher. It is public and hidden from IntelliSense because generated routes take it as a parameter. It holds the scope's services, the caller accessor, `SinewOptions`, the `TimeProvider`, the telemetry, the policy evaluator (if one is registered), a logger and the nesting depth. Generated code calls `scope.GetRequiredService<T>()` to resolve handlers, behaviors and hooks. There is no per-scope slot cache, route table or pooled timeout source; every resolution goes through the container.

The nesting depth counts every dispatch in flight in the scope. Concurrent dispatches in one scope count together. A parallel event handler runs in a child scope and starts from the depth of the dispatch that started it.

### Outcome and failure

Stages before the handler return an `Outcome<TResult>`, an internal struct that holds either the value or a `Failure`. `Failure` is an internal record with a `FailureKind`, a code, an optional detail and optional per-field errors. Success carries no failure, so it allocates nothing.

`SendAsync` throws `DispatchFailedException` for an expected failure. It has one type, so a caller catches one thing. `Kind` is a `FailureKind` (`Shed`, `Denied`, `Invalid`, `NotFound`, `Conflict` or `Error`) and `Problem` is a `DispatchProblem` with `Kind`, `Status`, `Code`, `Detail` and `Errors`. `DispatchProblem` is not an ASP.NET Core `ProblemDetails`; the HTTP adapter writes that.

`DispatchResult<T>` is the public result of `TrySendAsync`. It stores the failure fields and builds the `DispatchProblem` when `Problem` is read, so a failure that a caller only checks with `IsSuccess` allocates no problem object.

### Continuation

`Next<TMessage, TResult>` is a struct, not a delegate:

```csharp
public readonly struct Next<TMessage, TResult> where TMessage : IMessage
{
    public ValueTask<TResult> InvokeAsync(TMessage message, CancellationToken ct);
}

public interface IPipeline<TMessage, TResult> where TMessage : IMessage
{
    ValueTask<TResult> InvokeStage(int stage, TMessage message, DispatchScope scope, CancellationToken ct);
}
```

A behavior calls `next.InvokeAsync(message, ct)`. The struct holds three fields (the route, the scope and the index of the next stage) and refers only to objects that already exist, so creating it allocates nothing. The generated route implements `IPipeline`. Its `InvokeStage` switches on the stage index to call the next behavior, and the last index runs the before hooks, the handler, the after hooks and the finally hooks. Stream behaviors (`IStreamBehavior<,>`) use a delegate instead of `Next`, because a stream is long-lived.

## Algorithms

### Stage order

The order below is the order in `Route<TMessage, TResult>` and in the `Pipeline` list that the generator writes into each `RouteDescriptor` and the route manifest.

| # | Stage | Responsibility | Expected failure (code) |
|---|---|---|---|
| 1 | Telemetry | Start an `Activity` when a listener is attached; record the duration when the histogram is enabled | None |
| 2 | Admission | Fail when the token is already cancelled (throws `OperationCanceledException`), when the nesting depth is at `SinewOptions.MaxNestingDepth`, or when the caller's deadline has passed | `Error` (`max-nesting-depth`), `Shed` (`deadline-expired`) |
| 3 | Access guard | No caller: denied. Internal route: allowed. Protected route: caller kind in `Callers`, then the policy through `IAccessPolicyEvaluator` | `Denied` (`no-caller-context`, `caller-kind-not-allowed`, `no-policy-evaluator`, `policy-denied`) |
| 4 | Validation | `IValidator<TMessage>` instances, only when the message has validators | `Invalid` (`validation-failed`) |
| 5 | Resource authorization | `IResourceAuthorizer<TMessage>`, only when one exists | `Denied` (`resource-denied`) or `NotFound` (`resource-not-found`) |
| 6 | Behaviors | `IBehavior<TMessage, TResult>` in woven order | Behavior-defined |
| 7 | Before hooks | `IBeforeHandler<TMessage>`: continue, stop with a result, or fail | `NotFound`, `Invalid`, `Denied` (codes `not-found`, `invalid`, `forbidden`) |
| 8 | Handler | `HandleAsync`, resolved from the dispatch's DI scope | Exceptions |
| 9 | After hooks | `IAfterHandler<TMessage, TResult>`, skipped when a before hook stopped the dispatch | Exceptions |
| 10 | Finally hooks | `IFinallyHandler<TMessage>`, always, with the exception or `null` | None: a failing hook is logged (event ID 2) and never rethrown |

Admission rejections happen before the dispatch counts as in flight. The gate is synchronous and allocation-free. An access policy is awaited only when the route names one. A route without validators or authorizers skips stages 4 and 5.

Stages 1 to 5 return an `Outcome<T>` and do not throw for expected failures. Stages 6 to 10 run inside the behavior chain, whose continuation returns `TResult`. A failure from a before hook, and the failure of a nested dispatch that a handler did not catch, therefore cross the behaviors as a `DispatchFailedException`. The route catches it at its boundary and turns it back into a failure. A finally hook runs on every path through stages 7 to 9, including a before hook's stop or failure.

The stages the design adds are the rate limit (between access and validation) and the unit of work (between the behaviors and the before hooks). Neither is built.

### Generated route

The generator emits a class per message that derives from `Route<TMessage, TResult>`. This one is the `PlaceOrder` snapshot of the generator tests (`tests/Sinew.Generators.Tests/Snapshots/PlaceOrder.route.verified.txt`), shortened by removing `global::` prefixes. The base class runs stages 1 to 5. The generated class supplies the validator call and the handler call.

```csharp
internal sealed class Shop_Orders_PlaceOrder_Route : Route<PlaceOrder, OrderReceipt>
{
    public static readonly Shop_Orders_PlaceOrder_Route Instance = new();

    private Shop_Orders_PlaceOrder_Route()
        : base(new RouteDescriptor(
            "Shop.Orders.PlaceOrder", RouteKind.Command, AccessLevel.Protected, "Orders.Place", (CallerKinds)3,
            hasValidation: true, hasResourceAuthorizer: false,
            pipeline: ["Telemetry", "Admission", "Access", "Validator:Shop.Orders.PlaceOrderValidator", "Handler:Shop.Orders.PlaceOrderHandler"]))
    {
    }

    protected override async ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, DispatchScope scope, CancellationToken ct)
    {
        var result = await scope.GetRequiredService<PlaceOrderValidator>().ValidateAsync(message, ct).ConfigureAwait(false);
        return result;
    }

    public override ValueTask<OrderReceipt> InvokeStage(int stage, PlaceOrder message, DispatchScope scope, CancellationToken ct) =>
        InvokeHandlerAsync(message, scope, ct);

    private static ValueTask<OrderReceipt> InvokeHandlerAsync(PlaceOrder message, DispatchScope scope, CancellationToken ct) =>
        scope.GetRequiredService<PlaceOrderHandler>().HandleAsync(message, ct);
}
```

- A route without hooks returns the handler's `ValueTask` directly. With hooks, `InvokeHandlerAsync` becomes an async method that runs the before hooks, the handler, the after hooks and, in a `finally`, the finally hooks.
- `Route<TMessage, TResult>.RunAsync` is not an `async` method, so a dispatch whose stages complete synchronously allocates no state machine. It switches to an async method only when a stage is still pending.

### Send and TrySend

| Call | Expected failure (`Shed`, `Denied`, `Invalid`, `NotFound`, `Conflict`) | Exception from handler or behavior | Caller cancellation |
|---|---|---|---|
| `SendAsync` | Throws `DispatchFailedException` with `Kind` and `Problem` | Propagates unchanged | `OperationCanceledException` |
| `TrySendAsync` | Returns a `DispatchResult<T>` with `Failure` | Returns `FailureKind.Error` with code `unhandled-exception` and a fixed detail. The exception is logged (event ID 1) and counted as outcome `error` | `OperationCanceledException`, never mapped |

A message type with no registered route fails with `NotFound` and code `route-not-found`. The detail tells the reader to add a handler and call the module registration after `AddSinew()`. Endpoint bindings use `TrySendAsync`.

### Nested dispatch

A handler that injects `IDispatcher` and calls it dispatches nested: same DI scope, same `DispatchScope`, depth plus one. The built rules:

1. **Depth.** At `SinewOptions.MaxNestingDepth` (default 16, minimum 1) the call fails with `Error` and code `max-nesting-depth`. This stops accidental recursion before a stack overflow. The depth counts every dispatch in flight in the scope, so many `SendAsync` calls started at once in one scope count together.
2. **Caller.** Inherited unchanged. `AsSystem(reason)` and `ForTenant(id)` are not built.
3. **Admission.** The depth and the deadline are checked, as for any dispatch. There is no concurrency limiter, so there is no permit to take.
4. **Access, validation, resource authorization and behaviors** run for the nested route as for any other.
5. **Telemetry.** Each nested dispatch records its own activity and duration.
6. **Failure.** A failed nested `SendAsync` throws `DispatchFailedException` into the outer handler. If the handler does not catch it, it crosses the outer behaviors and ends the outer dispatch with the same failure.

Design, not built: if a transaction is open, a nested transactional route joins it, on stores with savepoints takes a savepoint and rolls back to it when the nested call fails, so the outer handler can catch the failure and continue. Nested calls never reserve idempotency receipts, because only the entry call carries a client key.

### Idempotent HTTP requests

This is built. It is not part of the dispatcher: `Sinew.AspNetCore` calls `IdempotentExecutor` (in `Sinew.Messaging`) around the dispatch.

- The receipt key is `(tenant, scope, key)`. The tenant is the caller's. For HTTP the scope is `http|{route}|{caller kind}|{user or service ID}|{acting for}`, so a key means something only to the caller that sent it, on one route.
- The request hash is SHA-256 over the message serialized with its JSON metadata, so whitespace and property order in the body do not cause a false conflict.
- A key is 1 to 255 printable ASCII characters. The receipt window is the route's `WithIdempotency` window, or `IdempotencyOptions.DefaultWindow` (24 hours).
- The result is stored as the status code, content type and body of the response, and replayed byte for byte. No size limit is applied by the executor.
- A dispatch that returns a problem is declined: the transaction rolls back, nothing is stored, the key stays free and the client gets the problem.
- An anonymous request takes the plain path and is denied there. It never touches a receipt, so a key cannot be used to probe another caller's requests.
- On PostgreSQL the claim is `INSERT ... ON CONFLICT (tenant, scope, key) DO UPDATE ... WHERE r.expires_at <= @now` on the `receipt` table. A second claim for a live key waits until the first transaction ends. A claim that affects one row owns the key. Otherwise the executor reads the stored row and compares the request hash. The in-memory store behaves the same.
- A route that uses `WithIdempotency()` with a store of your own that does not implement `IReceiptTransaction` fails with an `InvalidOperationException` that says so.
- Expired receipts are ignored by a claim. `IdempotentExecutor.PurgeExpiredAsync` only bounds storage.

The state diagram and the lock-based reservation of the design are in the section that follows.

## Design: unit of work (not built)

Everything from here to "Local event publishing" is the design record. Nothing in it is implemented. `[Transactional]`, `IUnitOfWork`, `IAfterCommit<,>`, `IExceptionHandler<,,>` and `IExceptionAction<,>` do not exist in `src/`.

### Unit of work

The stage would run for transactional routes and for any route with hooks. For a non-transactional route the transaction steps would be skipped and the order of the rest unchanged.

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
    stage messages returned by a pure handler in declaration order
 5  for each after hook in order: AfterAsync(message, result, ct)
 6  flush, inside the transaction, in this order:
      a. saga state (optimistic version check)
      b. business changes (enlisted DbContexts: SaveChangesAsync(acceptAllChangesOnSuccess: false))
      c. outbox rows (multi-row insert; binary COPY above a row threshold on PostgreSQL)
         and NOTIFY per touched shard on PostgreSQL
      d. idempotency receipt: Completed(requestHash, result)
      e. consumer dedupe record merge (offset checkpoint), when the dispatch came from the consumer host
 7  commit with CancellationToken.None
 8  accept DbContext changes; signal local relay workers for touched shards; eager-send unkeyed rows
 9  after-commit hooks (failures logged, never rethrown)
10  finally hooks (always; see below)
```

**Why this flush order.** Atomicity does not depend on statement order inside a transaction, but lock hold time does. The receipt row and, above all, the shared per-partition checkpoint row are the most contended rows, so they are written last, just before commit. Business rows and outbox inserts touch rows no other transaction holds.

**Commit is not cancellable.** Once step 7 starts, cancellation is ignored and only the database command timeout applies. Cancelling a commit in flight leaves the caller unsure whether it happened. The idempotency receipt (HTTP) or dedupe record (messages) makes a retry safe either way. The built `IdempotentExecutor` already commits with `CancellationToken.None`.

**Commit failure.** The dispatcher would not retry serialization failures and deadlocks by default (`UnitOfWork:RetryOnSerializationFailure`, `false`), because the handler may already have called an external system. HTTP callers retry with the same idempotency key. Message routes use the consumer's error actions.

### Idempotency reservation

The built reservation is described above. This section records the earlier design, which differs from it.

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
| PostgreSQL, SQL Server (design) | A transaction-scoped lock on the key hash, held by the first request's open transaction (`pg_advisory_xact_lock`, `sp_getapplock` with `@LockOwner = 'Transaction'`) | Blocks on the same lock for a bounded time, then probes again; after the timeout, `Conflict` with `Retry-After: 1` | Inserted in step 6d, in the same transaction as the business rows |
| Cosmos DB, DynamoDB (design) | A committed receipt item in state `InProgress` with an owner token and `leaseUntil`, written by a conditional create before the handler runs | Polls with backoff until `Completed`, lease expiry or the wait limit | A conditional replace (`owner token` matches) inside the same transactional batch or `TransactWriteItems` as the business items |

What differs in the built PostgreSQL store: it claims the key with `INSERT ... ON CONFLICT DO UPDATE` and lets the row lock of the first transaction make the duplicate wait. It has no advisory lock, no key hash, no time partitioning and no stored-result size limit. SQL Server and the NoSQL stores have no receipts.

Design notes that still hold for any lock-based reservation:

- The lock serializes all requests with the same key across instances. A second request blocks until the first commits (then it finds the completed receipt) or rolls back (then it finds nothing and runs).
- The request hash is computed over the bound contract, not the raw HTTP body.
- A fallback result produced by an exception handler (below) would not be stored: the transaction rolled back, so a retry runs the handler again.

On NoSQL stores the in-progress lease would guard against crashes. If the first request dies, another may take over after `leaseUntil`. The first request's late completion then fails its owner-token condition, and because completion is in the same transactional batch as its business writes, those writes fail too. One execution's effects commit, never two.

### Hooks and the transaction

| Hook | Runs | Inside the transaction | Failure effect |
|---|---|---|---|
| Before (`IBeforeHandler<T>`, built) | Before the handler | Design: yes, after the reservation | `Stop` returns the given result; `NotFound`, `Invalid`, `Forbidden` fail with that kind; an exception fails the dispatch |
| After (`IAfterHandler<T, R>`, built) | After the handler | Design: yes, before the flush | An exception fails the dispatch |
| After commit (`IAfterCommit<T, R>`, not built) | After commit and relay hand-off | No | Would be logged and counted; never rethrown |
| Finally (`IFinallyHandler<T>`, built) | Always, last, with the exception or `null` | No | Logged; never masks the original exception |

Before hooks would run after the reservation on purpose: a retried `CancelOrder` that already succeeded must get its stored result, not a fresh "order already cancelled" from the hook. Today the HTTP receipt is claimed before the dispatch, so the same holds for idempotent HTTP routes.

### Exception handlers and actions

Not built. The design wraps the unit of work and handler, inside the behaviors, so behaviors see a fallback result as a normal return.

1. An exception escapes the handler, a hook or the flush. The transaction is rolled back first.
2. If the exception is `OperationCanceledException` and the caller's token is cancelled, skip to step 5: cancellation never produces a fallback.
3. **Actions.** Every `IExceptionAction<TMessage, TException>` whose `TException` matches runs, in woven order. An action that throws is logged and never replaces the original exception.
4. **Handlers.** Matching `IExceptionHandler<TMessage, TResult, TException>` instances are tried from the most specific exception type to the least (by inheritance depth), then in woven order. The first handled result ends the search and is returned.
5. Finally hooks run, then the exception (or fallback) leaves the stage.

On a message route a handled exception would mean the message was processed successfully. An unhandled one goes to the consumer host's error actions.

## Local event publishing

`PublishAsync<TEvent>` where `TEvent : IEvent` and the event is not an `IIntegrationEvent` runs local handlers inline through the event's publish strategy. The dispatcher finds the routes by the event's runtime type. Each module that has handlers for the event contributes one route. The routes run one after another in registration order.

| Strategy | Scope and transaction | Order | Failure |
|---|---|---|---|
| `Sequential` (default; change with `SinewOptions.DefaultPublishStrategy`, or `[PublishStrategy]` per event) | The caller's scope | Deterministic: handlers ordered by full type name | The first exception stops the loop and propagates |
| `Parallel` | Each handler in a child DI scope with the caller context copied. The child scope does not inherit the current store transaction | Concurrent; all run to completion | `AggregateException` with every failure |

- Each event route runs the same admission and access steps as a command route (a caller must be set, the depth and deadline are checked) before its handlers. An event with no handlers still needs a caller, so a missing caller does not depend on who listens. Events have no validation, behaviors or hooks.
- A custom `IEventPublisher` and the downgrade of `Parallel` inside a unit of work are not built.
- `PublishAsync` of an `IIntegrationEvent` never runs handlers inline. It goes to the integration event publisher, which stages an outbox row. When messaging is not configured, the call throws `InvalidOperationException` instead of falling back to local handlers, so a configuration mistake cannot silently keep events in process. A consumer in the same service handles the event after the relay delivers it. The consumer host runs the in-process handlers of a received event through `ILocalEventDelivery`.

## Staging integration events

Built for integration events published through `PublishAsync`. The transaction is the one the application made current with `StoreTransactionAccessor.Use`. With none current, the event is written in its own transaction that commits before `PublishAsync` returns. That is durable but not atomic with the caller's business writes, and it is counted separately. See [ADR M1](/adr/M1-dispatcher-to-outbox).

1. The stager looks up the event's registered contract. An unregistered type, or an inbound-only contract, throws `InvalidOperationException`.
2. It assigns the message ID, a UUID version 7 in text form unless the options set one. The ID is never regenerated.
3. It takes the tenant from the caller. The user identity is not copied to the message.
4. It serializes the event, applies encryption where the contract asks for it, and hashes the stored bytes ([envelope and codecs](/design/envelope-and-codecs)).
5. It adds the row to the transaction. The relay sends it after commit.
6. An event of a destination marked with `PublishDirect` bypasses the outbox and is sent before `PublishAsync` returns ([direct publish](/guide/messaging/direct-publish)).

Not built: remote commands, `PublishToTopicAsync`, and the analyzer rule that flags the "durable but not atomic" case.

## Cancellation and deadlines

- The caller's `CancellationToken` passes to the stages and the handler unchanged. A token that is already cancelled stops the dispatch before any stage runs.
- The caller's deadline (`ICallerContext.Deadline`) is checked at admission. A call whose deadline has passed fails with `Shed` and code `deadline-expired`. The HTTP adapter maps that code to 504 and other shed failures to 503. The ASP.NET Core adapter takes the deadline from the endpoint's request timeout.
- The deadline is not combined with the token and does not cancel work in progress. Handlers that want to stop at the deadline read `ICallerContext.Deadline`.
- A nested dispatch inherits the deadline through the inherited caller context.
- Finally hooks receive `CancellationToken.None`, so cleanup runs after the caller cancelled.
- Not built: `[Timeout]`, a combined timeout source, and a 504 for a deadline that fires during execution.
- Design, not built: durable messages never inherit the deadline ([ADR-005](/design/#architecture-decision-records)). Staging copies tenant, correlation and causation, never the deadline. The staging code today copies only the tenant from the caller.

## Concurrency and failure analysis

The rows marked "design" describe the unit of work and are not built.

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Handler throws on an idempotent HTTP route | Exception in the handler | `IdempotentExecutor` rolls back the receipt, the handler's writes and staged events; finally hooks run | Business rows, receipt and outbox rows commit together or not at all |
| Dispatch returns a problem on an idempotent HTTP route | Problem in the dispatch result | The executor declines and rolls back; the key stays free | A failed request leaves no receipt |
| Two requests with one key, concurrently | The second claim waits on the first transaction | Returns the first result after commit; runs after rollback; 409 with `Retry-After: 1` after `ConcurrentWait` | One execution per key per window |
| Same key, different body | The stored request hash differs | 409 | A key never yields two different effects |
| Process dies after commit, before response | Client retries with the same key | The stored response is replayed after the access check | Retried requests are not re-executed |
| Connection lost during commit | Exception from commit | Outcome unknown to the caller; the caller retries with the key | The receipt makes the retry safe |
| Nested call recursion | Depth counter | `Error` at `MaxNestingDepth` | No stack overflow from dispatch |
| Process dies holding a NoSQL in-progress lease (design) | `leaseUntil` passes | The next request takes over with a new owner token | The late owner's completion and business writes fail together |
| After-commit hook fails (design) | Exception after commit | Logged and counted | Committed work is never rolled back by an after-commit hook |
| Nested transactional call fails and the outer handler catches it (design) | Savepoint rollback | Nested writes and staged messages are discarded; the outer call continues | The outer transaction stays usable |

## Performance considerations

These are design targets, not measured results. Measured numbers, with the machine named, are on the stage status page (`docs/engineering/stages.md`).

- Generated straight-line stages. A stage that does not apply to a route is not generated.
- Telemetry checks `HasListeners()` before it starts an activity, and checks whether the histogram is enabled before it reads the clock.
- `Next` is a struct. A dispatch that completes synchronously allocates no state machine.
- The gate is synchronous. It awaits the policy evaluator only when the route names a policy.
- Internal routes only check that a caller is present.

Not built: policy decision caching, pooled timeout sources and the per-scope slot cache of the design.

## Configuration

These are code options. None is bound from configuration keys today.

| Option | Default | Meaning |
|---|---|---|
| `SinewOptions.MaxNestingDepth` | `16` | Maximum nested dispatch depth. Valid range: 1 or more |
| `SinewOptions.DefaultPublishStrategy` | `Sequential` | Strategy for local events without `[PublishStrategy]` |
| `IdempotencyOptions.DefaultWindow` | 24 hours | Receipt lifetime when the route sets none |
| `IdempotencyOptions.ConcurrentWait` | 10 seconds | How long a duplicate waits for the first request. Applies only when the executor owns the transaction |

Set the first two in the callback of `AddSinew`. Set the idempotency options with `ConfigureIdempotency` on the messaging builder. The design's `Sinew:Dispatch:*`, `Sinew:UnitOfWork:*`, `Sinew:Idempotency:MaxWindow`, `Sinew:Idempotency:MaxStoredResultBytes`, `Sinew:Store:Outbox:CopyThreshold` and `Sinew:Telemetry:SampleRatio` keys do not exist.

## Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.dispatch.duration` | Histogram (s) | `sinew.route`, `sinew.outcome` (`success`, `shed`, `denied`, `invalid`, `not_found`, `conflict`, `error`, `cancelled`) |
| `sinew.idempotency.requests` | Counter | `outcome` (`executed`, `replayed`, `mismatch`, `in-progress`, `declined`) |
| `sinew.outbox.publish` | Counter | `sinew.staging` |

A dispatch for a message with no route records `sinew.dispatch.duration` with the message type as the route tag and outcome `not_found`.

Traces: the activity source is `Sinew`. Each dispatch starts one `dispatch {route}` activity when a listener is attached, with `sinew.route` and `sinew.outcome` tags and an error status when the outcome is `error`. The messaging package starts its spans on the same source. The canonical metric list is in [metrics](/reference/metrics).

Not built: `sinew.dispatch.active`, `sinew.uow.commit.duration`, `sinew.hook.after_commit.failures`, the `sinew.caller.kind` tag and a sampling ratio per route.

Logs: event ID 1 is an unhandled handler exception on a route, and event ID 2 is a failing finally hook. Event ID 3, in the category `Sinew.Audit`, is a scope that `CreateSystemScope` created.

## Testing

- **Unit tests** run generated routes through the dispatcher (`tests/Sinew.Tests`).
- **Generator snapshots** pin each generated route and the route manifest, including the `Pipeline` stage list.
- **Idempotency** is covered by the receipt conformance cases in `Sinew.Testing.Conformance`, run against the in-memory store and PostgreSQL (`OptionalStoreConformance.cs`, `PostgreSqlOptionalStoreConformance.cs`).
- Not built: allocation gates for each stage combination, crash-point fault injection around a unit of work, and the deterministic simulation of reservation and lease takeover described in [testing strategy](/design/testing-strategy).

## Open questions

- Whether `DispatchResult<T>` should expose the caught exception for `FailureKind.Error`.
- Whether to retry serialization failures automatically for routes whose handlers are declared free of external side effects. Only relevant once a unit of work exists.
- Whether the unit of work is built at all. The idempotent executor and `StoreTransactionAccessor` cover the cases that exist today.

## Related

- [Source generator](/design/source-generator)
- [Caller identity and access](/design/caller-identity-and-access)
- [Admission control](/design/admission-control)
- [Middleware](/guide/handlers/middleware)
- [Idempotency](/guide/durability/idempotency)
- [Local events](/guide/handlers/events)
