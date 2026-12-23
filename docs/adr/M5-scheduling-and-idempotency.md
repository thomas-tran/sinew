---
title: "M5: scheduling and idempotency share the outbox transaction path and the store's capability interfaces"
description: Decision to let scheduling and idempotency share the outbox transaction path and the store capability interfaces.
type: design
area: messaging
verified: 0e051d9
---

# M5: scheduling and idempotency share the outbox transaction path and the store's capability interfaces

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory and PostgreSQL stores. Not verified: any broker, clock skew between instances. Status note: the record was written as proposed; the code it describes exists, so read it as the decision that was implemented. Not built: `[Idempotent]`, the `[Transactional]` unit of work, native broker scheduling.
:::

**Status:** Proposed by the implementer on 2026-12-06, not yet reviewed by the product owner. Open to change until the public API is frozen (release gate 1) · **Roadmap:** 0.4, 0.5 · **Builds on:** [M1](M1-dispatcher-to-outbox.md)

## Context

Roadmap 0.4 exposes scheduling (`ScheduleAsync`, cancel, recurring schedules) and 0.5 adds idempotency (handler-level receipts, and `Idempotency-Key` on HTTP routes). The store already had the hard parts: an outbox row with a due time, claim by due time, and cancel-before-claim. What had to be decided before 1.0, because public API cannot change after it:

1. Where scheduling lives on the public surface.
2. How the store SPI grows without breaking the other store implementations (EF Core is being built in parallel).
3. What a schedule ID is, and what cancel promises.
4. How recurring schedules are stored and fired once.
5. How a receipt is claimed, completed and expired, and what its result bytes are.
6. How the HTTP binding finds, scopes and compares keys.

**Invariants.** A scheduled or recurring message is staged if and only if the transaction that stages it commits. A recurring due time is staged once however many instances run a scheduler. A receipt exists if and only if the work it guards committed, and a replay returns exactly what the first run returned. Time decisions use `TimeProvider`, so tests drive a fake clock. No new package with a licence other than MIT, Apache-2.0, BSD or MPL-2.0.

**Interop in force.** The message ID and correlation ID are becoming opaque strings end to end. Idempotency keys, receipt scopes, recurring names and schedule IDs are therefore text here and never assume a GUID. The one place a GUID still shows is the store's outbox row key, which the schedule ID converts to and from at the boundary.

## Decision

### 1. Scheduling is a separate scoped service, `IMessageScheduler`

`ScheduleAsync(message, DateTimeOffset)`, `ScheduleAsync(message, TimeSpan)` and `CancelScheduledAsync(ScheduledMessageId)` are on a new interface, resolved from the DI scope. `IDispatcher` is unchanged.

| Option | For | Against |
|---|---|---|
| A. Members on `IDispatcher` (the design's `dispatcher.ScheduleAsync`) | One entry point | A new interface member breaks every implementer (test fakes, the MediatR shim), now and after 1.0. This is the argument that decided M1. |
| B. Extension methods on `IDispatcher` | Reads like A | An extension has no state and needs the scope's accessors, so it would resolve services from the dispatcher through a back door. |
| C. `IMessageScheduler`, scoped (chosen) | No change to `IDispatcher`; its dependencies (transaction accessor, caller, clock) are plain constructor parameters | One more type to inject. |

Scheduling stages through the same `MessageStager` and the same `ScopeTransactions` rule as `PublishAsync`: join `StoreTransactionAccessor.Current`, or open a short transaction of its own that commits before the call returns. The scheduled row carries the caller's tenant and a due time. A negative `TimeSpan` throws. A due time in the past is sent as soon as the relay runs. The counter `sinew.schedule.scheduled` carries the same `sinew.staging` tag as `sinew.outbox.publish`, so a service can alert on `own-transaction`.

### 2. SPI additions are optional capability interfaces on the store transaction

Receipts (`IReceiptTransaction`) and recurring state (`IRecurringTransaction`) are separate interfaces that a store's `IStoreTransaction` may also implement. Callers test with `is`; a store that does not implement one gets a clear `InvalidOperationException` naming the store. Adding a member to `IStoreTransaction` would break the EF Core store that is being written against it now.

The conformance kit follows the same rule. Three cases were added to the existing `StoreConformanceTests` (cancel semantics under an open transaction, which every store already had to satisfy). Receipts and recurring each have their own opt-in class (`ReceiptStoreConformanceTests`, `RecurringStoreConformanceTests`), so an existing kit consumer is not forced to run them. The in-memory and PostgreSQL stores pass all of them.

### 3. A schedule ID is text; cancel is exact before the claim and a no-op after it

`ScheduledMessageId` wraps a string. Today it holds the staged message's ID in GUID form, converted at the boundary; text that is not a GUID names nothing and cancels nothing. It is not an `Id`-typed message identity, so the move to string message IDs changes the conversion and nothing else.

Cancel returns `true` only if the row was still waiting. It returns `false` for a row that is already sent, already claimed by a relay, already cancelled, of another tenant, or unknown. There is no tombstone, so a cancel that loses the race with a claim cannot stop the send, and the receiving handler must check the state it acts on. The design's native-broker cancellation and cancellation marker are not built.

Exactness needed one change. In PostgreSQL, a cancel inside an open transaction holds a row lock and `SKIP LOCKED` makes the relay pass over the row, so a cancel that has not committed already hides the row. The in-memory store now models this: a row cancelled by an open transaction is skipped by claims, and a rollback makes it claimable again. This is covered by the kit, so every store must behave this way.

### 4. Recurring schedules: store state, version compare-and-set, deterministic occurrence IDs

The store keeps one row per schedule name: the schedule text, the next due time, the last fired due time and a version. `RecurringScheduler.TickAsync` lists due rows, and for each opens a transaction that advances the row with `AdvanceRecurringAsync(name, expectedVersion, ...)` and stages the occurrence in that same transaction. If the advance returns `false`, another instance won and nothing is staged.

The staged message ID is `RecurringScheduler.OccurrenceId(name, due)`: a version 7 GUID whose timestamp is the due time in milliseconds and whose other bits come from a SHA-256 of the name. It is deterministic, so even if two stagings of one occurrence happened (a store without the compare-and-set), the outbox and the consumer's inbox see one ID. Recurring names are text and the ID is derived, not generated, so the string-ID move does not affect it.

| Option | For | Against |
|---|---|---|
| A. Lease per schedule, as the design says | Matches the design | A lease needs a holder to renew and a sweeper to expire; every due time pays two writes for a decision a version check already makes. |
| B. Compare-and-set advance in the staging transaction (chosen) | One write decides the winner, atomically with the staging; a crash anywhere leaves the row due, so the next tick retries | Instances all poll the due list; losing instances do a read and a failed update. |

Policies built: `Missed.RunOnce` (default; one catch-up for the latest missed due time, however many were missed) and `Missed.Skip`. An occurrence counts as missed when the tick is later than `MissedThreshold` (default one minute) after its due time, so a tick a few seconds late never skips a run. Not built: overlap policy, pause and resume, time zones, and marking a schedule that is no longer in code as orphaned (it stays stored and does not fire). `SyncAsync` refuses a message with no registered contract and a schedule with no future date, at start, not at the first due time.

**Schedule syntax.** `RecurringSchedule.Every(interval)` is anchored to the Unix epoch (whole seconds, at least 1), so the same interval fires at the same instants after a restart. `RecurringSchedule.Cron(text)` is a small in-house parser: five fields (minute first) or six (second first), UTC, with `*`, lists, ranges, steps, month and weekday names, and Sunday as 0 or 7. When both day-of-month and day-of-week are restricted, either matching is enough (the Vixie rule; a field that starts with `*` counts as unrestricted). It returns no next time for an unsatisfiable date such as 30 February. No cron library is used: the ones that exist are either not permissively licensed or bring time zone handling that is out of scope. The parser is checked against a brute-force oracle with a property test.

### 5. Receipts: claim first, complete later, in one transaction

`IReceiptTransaction.ClaimReceiptAsync(key, requestHash, retention)` inserts the receipt, `CompleteReceiptAsync` stores the result, and the owner commits both with the work. A concurrent claim of the same key waits for the first transaction to end, as an inbox record does (`INSERT ... ON CONFLICT` in PostgreSQL), then sees its outcome:

| Found | Outcome |
|---|---|
| Nothing, or an expired receipt | `Claimed`: the caller runs the work |
| A committed receipt with the same request hash | `Replay`: the stored bytes |
| A committed receipt with another hash | `RequestMismatch` |

A claim by a transaction that later rolls back leaves nothing, so the waiter's claim then succeeds and the work runs. A committed receipt with no result (the owner committed without completing) is a programming error and throws.

**Result serialization.** The store keeps opaque bytes. `IdempotentExecutor` has two forms: a low-level one with bytes in and out, and a typed one that hashes the request with its `JsonTypeInfo` and stores the result as JSON with another. HTTP stores a small frame (version, status, content type, body), described below. The store never interprets the bytes, so a different serializer is a caller decision.

**Executor.** `IdempotentExecutor` joins `StoreTransactionAccessor.Current` if there is one and otherwise opens a transaction, makes it current for the work, and commits. The key is the caller's tenant, a scope you name, and the key. In an owned transaction a duplicate waits at most `ConcurrentWait` (default 10 seconds, on `TimeProvider`) for the first request, then gets `InProgress`. In a joined transaction there is no timed wait, because cancelling a statement can abort the owner's whole transaction in PostgreSQL. The work may return no result (`Declined`): in an owned transaction that rolls back, so the key stays free; in a joined one it throws, because the executor cannot roll back what it does not own.

**Retention.** A receipt expires `retention` after its claim, on the store's clock (default 24 hours, overridable per call and per route). An expired receipt is ignored at claim time and replaced, so correctness does not depend on cleanup. `PurgeExpiredAsync` deletes expired rows to bound storage; nothing schedules it yet (the consumer host does, 0.2). The design's time-partitioned drop is not built.

### 6. HTTP: opt in per route, scope by caller, hash the bound message

`.WithIdempotency(requireKey = false, window = null)` on the builder `MapCommand` returns adds endpoint metadata. There is no `[Idempotent]` attribute: the design put it on the message, which is shared with non-HTTP entries and the generator, and the receipt policy of a route is a property of the route. The header is `Idempotency-Key`: one value, 1 to 255 printable ASCII characters without spaces, otherwise 400.

- **Scope.** Route ID, caller kind, subject (user or service) and `ActingFor`, plus the tenant added by the executor. A key means something only to the caller that sent it on that route. An anonymous request never reaches the store: it takes the ordinary path and is denied.
- **Same key and same request:** the stored response with `Idempotent-Replayed: true`. **Same key, different request:** 409 ProblemDetails, per the docs (422 was the alternative in the roadmap text; the docs say 409). **In flight past `ConcurrentWait`:** 409 with `Retry-After: 1`. **Missing key on a route that requires one:** 400.
- **Request hash.** SHA-256 of the bound message serialized again with its `JsonTypeInfo`, not of the wire bytes, so whitespace, property order and casing in a retry do not make it a different request. Route and query values are part of the message, so they are covered.
- **What is stored.** Only a success (200 with the JSON body, or 204). A problem response (validation, denial, 500) is not stored and the receipt rolls back, so a retry with the same key runs again. This is the safe choice for a transient 500, and it means a request that is denied today is retried, not replayed.
- **Replay did not re-evaluate access. Superseded in `1.0.0-rc.2`:** a replay now runs the access steps of the route before it sends the stored response ([threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md) F18). The rest of this item is the original decision. The access check runs inside the dispatch, which a replay does not enter. The scope keeps another caller from reading the receipt, but a caller who lost access since the first request can still replay a success within the window. The design said the receipt is returned only after the access check; that is not what is built.
- **Dependency.** `Sinew.AspNetCore` now references `Sinew.Messaging`. A service that does not use idempotency pulls the assembly in but never resolves it. A route that asks for idempotency with no `AddSinewMessaging()` answers 500 and logs the cause.

## Consequences

- **Atomicity with business data.** Receipts commit with whatever shares the store transaction. The OutboxShop sample shows the full case: the handler opens its own database transaction, joins the store to it, and the executor joins the same one, so the receipt, the order, the event and a reminder commit together. On the HTTP binding the executor owns the transaction, so only events staged through Sinew join it. A handler that writes to its own database inside such a route is not atomic with the receipt and must be idempotent itself, or move the route's work into a handler that follows the sample.
- **No new cost on the local dispatch path.** Nothing here runs unless a route, handler or scheduler asks for it.
- **Cost of a keyed request.** One claim statement (plus a read when the key already exists), one completion update and one commit on top of the work. Not measured; no benchmark was run for this change.
- **Operations.** Counters: `sinew.schedule.scheduled`, `sinew.schedule.cancelled`, `sinew.recurring.runs` and `sinew.idempotency.requests`. A tick failure is logged (event 300) and retried at the next tick. Receipts and recurring state are two new PostgreSQL tables added by the idempotent schema script; the schema version is unchanged, and an existing database gains the tables the next time `EnsureAsync` runs.
- **Clock skew.** Receipt expiry and `Every` use one clock (the store's), but PostgreSQL stores the timestamps the application computed, so instances with skewed clocks disagree about expiry and about due times by the skew. Keep hosts on NTP.
- **Not decided here.** The per-consumer setting for "same ID, different payload" (interop in force) touches the inbox, not receipts. Receipt keys are scoped by tenant, but tenancy beyond the caller's tenant string is unchanged.

## Addendum, 2026-12-23: the `[Idempotent]` attribute

**Status:** a recommendation, proposed by the implementer on 2026-12-23, not reviewed. Nothing is built.

**`[Idempotent]`: do not build; decision 6 stands.** The attribute would mark a command and let every entry apply a receipt. Only one entry has a key to apply it with. On HTTP the key is a header, and whether it is required and how long it is kept is chosen per route with `.WithIdempotency(requireKey, window)`. On the message path the inbox already makes a redelivery harmless, and a job or a handler that calls `IdempotentExecutor` names its own scope and key. A command dispatched in the process with the attribute would look protected and would not be. The one thing it could add is a reminder that a command must not be exposed over HTTP without a key. If that turns out to be a real mistake, an analyzer or a startup check on the route is enough and changes no behaviour.

## Not built

A hosted service that runs `RecurringScheduler.RunAsync` and purges receipts (0.2); overlap, pause, resume and time zones for recurring schedules; a cancellation tombstone and native broker cancellation; `[Idempotent]` and the unit-of-work stage; the time-partitioned receipt drop; configuration-section settings (`Sinew:Idempotency:*`). The EF Core store implements the two capability interfaces since 2026-12-23.
