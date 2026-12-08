---
title: "M1: PublishAsync stages integration events in a scope-bound store transaction"
description: Decision to stage integration events in a store transaction bound to the DI scope.
type: design
area: durability
verified: 0e051d9
---

# M1: PublishAsync stages integration events in a scope-bound store transaction

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store and PostgreSQL 17.6 in Docker. Not verified: a real broker. Not built: contract registration by the source generator, the `[Transactional]` unit of work, `PublishToTopicAsync`.
:::

**Status:** Accepted by the product owner on 2026-12-06, open to change until the public API is frozen (release gate 1) · **Roadmap:** 0.1

## Context

`IDispatcher.PublishAsync` ran in-process handlers only. The design says an integration event never runs handlers inline: it is written to the outbox in the same transaction as the business change, the relay sends it after commit, and a consumer handles it. Four things had to be decided before 1.0 because public API cannot change after it:

1. How `PublishAsync` finds the store transaction to write into.
2. What it does when there is none.
3. How the transaction of another data-access layer (EF Core, later) joins.
4. What the registration and contract surface looks like.

**Invariants.** An event is staged if and only if the business transaction commits. A committed event is never lost. A resend carries the original message ID, so a consumer's inbox can remove the duplicate. The mechanism adds no allocation to the local dispatch path and uses no reflection on it.

## Decision

### 1. Transaction discovery: explicit enlistment, bound to the DI scope

The application makes a store transaction current for its DI scope with `StoreTransactionAccessor.Use(transaction)`, which returns a disposable that restores the previous one. `PublishAsync` stages into `StoreTransactionAccessor.Current`. The accessor is a scoped service. It is not `AsyncLocal`, and no member is added to `IDispatcher`.

Options considered:

| Option | For | Against |
|---|---|---|
| A. Ambient `AsyncLocal` transaction | No call needed in application code | Flows into fire-and-forget tasks that outlive the commit and stage into a finished transaction. Invisible in code review. Costs an allocation per async flow that sets it. The design says nothing uses `AsyncLocal`. |
| B. Explicit argument: `PublishAsync(evt, transaction, ct)` | Visible, no hidden state | A new member on `IDispatcher` breaks every implementer (the test fakes, the MediatR shim) now and after 1.0. Handlers deep in a call chain do not have the transaction and would need it threaded through every signature. |
| C. `System.Transactions.Transaction.Current` | Standard ambient model | Npgsql enlistment is limited, escalation to a distributed transaction is a risk, it is not how EF Core owns its transaction, and it does not fit Native AOT goals. |
| D. Scope-bound accessor, explicit `Use` (chosen) | Visible at the one place the transaction begins; state belongs to the scope, so another request or a detached task never sees it; handlers and `IDispatcher` are unchanged; matches `ICallerContextAccessor` | The application must call `Use`. Forgetting it does not fail: see decision 2. Child scopes do not inherit it. |

`MessageStager.StageAsync(transaction, message)` stays public as the low-level, fully explicit form (option B for code that has the transaction in hand and no dispatcher).

### 2. No transaction in scope: stage in a short transaction of its own

When `Current` is `null`, `PublishAsync` opens a store transaction, stages the event and commits before it returns. The event is durable when the call returns but is not atomic with whatever the caller wrote elsewhere. This is what the design specifies ("outside one: write it immediately in its own short transaction"), and it is the right behaviour for an event with no business write behind it.

The alternative, throwing, is safer against a forgotten `Use` but makes the legitimate case (an event with no business write) fail. A mode switch can be added later without breaking callers, and turning an exception into success is also compatible, so the default does not box the API in. The risk is the silent loss of atomicity, so it is made visible instead of silent:

- Every published event is counted by `sinew.outbox.publish` with tag `sinew.staging` = `transaction` or `own-transaction`. A service that should always publish in a transaction can alert on `own-transaction`. The counter is not the design's `sinew.outbox.staged`, which counts committed rows: a joined transaction can still roll back after the call, so this one counts at staging time.
- Analyzer SNW0202 ("integration event published outside a transaction") is the design's lint for this; it is not built.

Once the own-transaction commit starts it ignores the caller's cancellation token, so the outcome is never ambiguous.

### 3. Joining another transaction, including EF Core later

Anything that can present itself as an `IStoreTransaction` can be passed to `Use`. For ADO.NET and Dapper on PostgreSQL that is `PostgreSqlMessageStore.Join(connection, transaction)`, which exists: it writes through the application's connection and transaction and never commits or rolls back on its own.

The EF Core store (roadmap 3.3) will be an `IStoreTransaction` whose `StageAsync` adds the outbox row to the `DbContext` change tracker, so `SaveChanges` writes it in whatever transaction EF opens, and whose `CommitAsync` does nothing. A small `DbContext` extension will call `Use`. This needs no change to `PublishAsync`, `IDispatcher` or `StoreTransactionAccessor`. What it does depend on is that a joined `IStoreTransaction` is allowed to defer its write to the owner's flush, so `IStoreTransaction.StageAsync` must stay free of the assumption that a row is visible to a reader once it returns. The store contract keeps that freedom. Not verified: no EF Core code exists yet.

### 4. Registration and contract surface

```text
services.AddSinew();
services.AddSinewMessaging(m =>
{
    m.UsePostgreSql(dataSource);            // or m.UseInMemoryStore()
    m.UseInMemoryTransport();               // the only transport built
    m.AddContract(Json.Default.OrderPlaced, destination: "orders");
});
```

- A separate call, not `AddSinew(o => o.UsePostgreSql(...))` as the design sketches. The core `Sinew` package must not reference messaging; extension methods on a builder type that lives in `Sinew.Messaging` let the store and transport packages add `Use...` without the core knowing them. It also lets `AddSinewMessaging` check that a store and a transport exist. The configuration-section form (`Sinew:Store:Provider`) is not built.
- `AddContract<T>` reads the wire name and version from `[Message]` on `T` with one `GetCustomAttribute<T>` call at startup. The attribute is the single place the contract is declared. The `JsonTypeInfo<T>` comes from the application's `JsonSerializerContext`, so the codec is trim-safe. The source generator does not emit contract registration yet (see Consequences).
- `Shards` is one property on the builder, applied to the stager and the relay, because a mismatch makes rows unreachable. A conflicting value in `ConfigureRelay` throws.
- `IIntegrationEvent : IEvent` and `[Message]` are in `Sinew.Abstractions`. A type that implements `IIntegrationEvent` and has a handler still gets a generated route, but `PublishAsync` does not call it.
- The seam between the dispatcher and the outbox is an internal interface (`IIntegrationEventPublisher`) that `Sinew.Messaging` implements through `InternalsVisibleTo`, as `Sinew.Compat.MediatR` and `Sinew.AspNetCore` already do. Making a member public later is compatible; removing one is not, so nothing public was added for it.
- `PublishAsync` of an integration event with no messaging configured throws `InvalidOperationException` that names `AddSinewMessaging`. It does not fall back to local handlers, because the meaning of a publish must not depend on a configuration that may be missing.

Public API added: `IIntegrationEvent`, `MessageAttribute` (Abstractions); `AddSinewMessaging`, `SinewMessagingBuilder` (`Services`, `Shards`, `ServiceName`, `UseInMemoryStore`, `AddContract`, `ConfigureRelay`), `StoreTransactionAccessor` (`Current`, `Use`); `UseInMemoryTransport`; `UsePostgreSql` (two overloads).

## Consequences

- The application writes one line, `transactions.Use(store.Join(connection, transaction))`, where it opens its transaction. A framework unit of work (`[Transactional]`) will make that line unnecessary for handlers; it will call `Use` for them, which is why the accessor is the right thing to build now.
- Events published from a child scope (parallel event handlers) go to the own-transaction path, not the caller's transaction, because the child scope has its own accessor. The design downgrades `Parallel` to `Sequential` inside a unit of work for this reason; that downgrade is not built.
- Handlers for an integration event declared with `IEventHandler<T>` in the same service are not invoked by `PublishAsync`. The consumer host delivers the event to them, see [ADR M3](M3-consumer-host.md). Before it, a consumer registers handlers with `MessageConsumer.Handle<T>`.
- Correlation and causation are not set by `PublishAsync` (a publish inside a consumer handler should use `ConsumeContext.StageAsync`). The caller's tenant is copied; the user identity is not, because the design leaves open whether it may travel in clear.
- Nothing starts the relay. A hosted service that runs `OutboxRelay.RunAsync` is part of the consumer host (0.2).
- `Sinew.Messaging` now references `Sinew`. Both are versioned together.
- Best-effort delivery (`[Delivery(BestEffort)]`), `PublishToTopicAsync`, remote commands through `SendAsync` and `[OrderingKey]` on a property are not built; the ordering key comes from the lambda passed to `AddContract`.

## Evidence

- `tests/Sinew.Tests/IntegrationEventTests.cs`: the dispatcher hands the event to the publisher, runs no local handler, fails clearly without messaging, denies without a caller, and honours a cancelled token.
- `tests/Sinew.Messaging.Tests/Publishing`: commit sends, rollback sends nothing, a failed business step after the publish rolls the event back, publish without a transaction is durable, the tenant is copied, the staging mode is counted, and the crash cases below on the in-memory store.
- `tests/Sinew.Store.PostgreSql.Tests/PostgreSqlOutboxPublishTests.cs` and `OutboxShopSampleTests.cs`: the same cases against PostgreSQL 17.6 (Testcontainers, `Category=Integration`), with the order row and the event in one ADO.NET transaction.
- Crash cases: a process that dies between commit and send is replaced by a new relay that sends the row; a send failure keeps the row and the next cycle sends it; a crash after the broker accepted the batch and before the mark leaves the row, which a later cycle resends with the same message ID, and the inbox runs the handler once.
- To prove the tests can fail, the publisher was temporarily changed to ignore the current transaction. The rollback tests failed on both stores.

## Limits

- At least once end to end. A resend is a duplicate on the wire; only a consumer with the inbox (or an idempotent handler) removes it.
- Per-key order can still invert when two transactions stage one key concurrently (roadmap 0.6, not changed here).
- The in-memory transport shares nothing between processes, so the sample and the tests run both sides in one process. No real broker was exercised.
