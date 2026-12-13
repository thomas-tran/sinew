---
title: "M14: Retention, observability gauges and receiver supervision"
description: Decision on retention of outbox, inbox and quarantine rows, observability gauges and receiver restart.
type: design
area: operations
verified: 0e051d9
---

# M14: Retention, observability gauges and receiver supervision

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory, PostgreSQL and EF Core stores (SQL Server on LocalDB). Not verified: a real broker, deletion on tables of millions of rows. Not built: per-tenant retention, giving up after n receiver restarts.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. Retention is off unless configured · **Roadmap:** 0.2 (retention), 0.3 (audit of replay), 0.7 (observability remainder) · **Scope:** `Sinew.Messaging` (store SPI, hosting, telemetry), `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Transport.InMemory`, `Sinew.Transport.AzureStorageQueues`, `Sinew.Testing.Conformance`, the guide pages [Retention](/guide/messaging/retention), [Consumer host](/guide/messaging/consumer-host) and [Messaging telemetry](/guide/messaging/telemetry)

## Context

Three gaps named in earlier ADRs share code and are decided together.

- Nothing deletes anything. [ADR M3](/adr/M3-consumer-host) and [M10](/adr/M10-consumer-lifecycle-and-failure-policies) both list retention as not built, and the quarantine table was off by default for that reason. Sent outbox rows, inbox records and resolved quarantine records grow for ever.
- Replay and discard of a quarantined message record no caller, so there is no answer to who did it and when.
- A receiver loop that dies is not replaced. The consumer host starts receivers once; a transport fault leaves a consumer silent with a healthy process and a green health check.
- Roadmap 0.7 lists outbox backlog and oldest-age gauges, consumer gauges, the settle span and saga spans as not built, and baggage is not carried.

## Invariants

1. **Retention never deletes inside the inbox dedupe window.** The window is a promise to the consumer; deletion counts from the creation of the record, and an open transaction's record is not touched.
2. **Nothing is deleted unless a setting says so**, except receipts past their expiry, which a claim already ignores.
3. **A cycle is bounded.** Rows per statement and statements per kind per cycle are limits, so one cycle never runs unbounded.
4. **Instances do not coordinate and do not collide.** Two instances delete different rows.
5. **Store time is the time provider the store was given**, passed to the statement as a parameter, as for every other time decision.
6. **A gauge cannot hurt the system it measures.** A store query never runs on a collector thread and runs at most once per interval per instance.
7. **Changes to the store SPI and the transport SPI are additive and opt-in**, tested with `is`, like receipts and quarantine.

## Decisions

### 1. Retention is a store operation plus a loop

`IRetentionStore` has four methods, one per kind, each taking a minimum age and a row limit and returning the number deleted. `RetentionHostedService` runs them on an interval, in the maintenance part of the host, and `UseRetention` sets what to delete. A store that does not implement the interface makes the host refuse to start when `UseRetention` is set. A store without a kind (the EF Core store has no receipts) answers 0.

Options considered:

| Option | For | Against |
|---|---|---|
| **A. Store operation plus host loop (chosen)** | Same shape on every store; works with any scheduler the host has; the kit tests the contract; multi-instance safe by row locking | Uses the application's database for deletes; competes with the relay |
| B. A database job (pg_cron, SQL Agent) | No application involvement; the database schedules its own work | Different per store and per cloud; not testable by the kit; invisible to metrics; the dedupe window would live in SQL, away from the options |
| C. Partitioned tables, dropping old partitions | Cheapest delete at volume; no bloat | Different per store; PostgreSQL declarative partitioning changes the primary key rules; SQL Server needs Enterprise or careful sliding windows; a large design on its own. Kept as a later option for adopters at volume |
| D. Delete inside the relay and the consumer as they work | No extra loop | Adds latency and lock waits to the hot path; the inbox delete would run per delivery |

### 2. How a delete is made safe under several instances

PostgreSQL and the PostgreSQL provider of the EF Core store select a batch of keys with `FOR UPDATE SKIP LOCKED` in a CTE and delete exactly those. SQL Server deletes from a CTE selecting `TOP (@max)` with `ROWLOCK, UPDLOCK, READPAST`. A row another statement has locked is skipped, not waited for. The in-memory store runs under its own lock.

On SQL Server, recording an inbox record takes an application lock on a hash of its key for the duplicate check, not a key-range lock, so a delete next to it does not wait for that transaction. It did, while the check used a key-range lock, and the kit case that covers an open transaction still uses keys that are not adjacent because of that. A store test in the EF Core project covers the adjacent keys on SQL Server 2022 in a container, with the default isolation level and with read-committed snapshot.

### 3. The inbox window is validated, not just documented

`RetentionOptions.Inbox` has a minimum of one hour and the host refuses a smaller value at start, with a message that says why. One hour is a floor against an obvious mistake (a window of seconds), not a recommendation: a lock timeout redelivers within minutes, and a broker redelivers for as long as its time to live. The guide says what to add up. The loop passes the configured value through unchanged; a consumer-level test shows a record inside the window survives and a redelivery after it is handled again.

Interaction with replay: a replay goes through the inbox. A message that was handled, whose record has since been deleted, is handled again on replay. The guide says to replay inside the window when the handler is not idempotent. Not decided here: whether replay should take a flag that skips the inbox check.

### 4. What the age of each kind counts from

- Outbox: from `sent_at`, a new column the relay writes when it marks a row sent. A row sent before the column existed has none and is counted from `due_at`, which is earlier, so it is deleted slightly early rather than never.
- Inbox: from the creation of the record. A redelivery does not extend it.
- Quarantine: from `resolved_at`. An active record is never deleted.
- Receipts: from the expiry the receipt already carries.

### 5. PostgreSQL schema: no version bump, an upgrade path that exists

The schema version stays at 3. The schema script is idempotent and adds `outbox.sent_at`, `quarantine.resolved_by`, `quarantine.resolution_note` and three indexes with guarded `ALTER` blocks, so a database created by an earlier build of version 3 is upgraded the next time the script runs (the host runs it at start). A test builds the old layout and checks the upgrade and that legacy sent rows are retained by `due_at`. No downgrade exists. Before 1.0 no upgrade path is required; this one costs nothing because the script was already idempotent. Bumping the version would have made an older build refuse a database a newer build had touched, which is a cost with no benefit here. The EF Core stores own their tables: the adopter adds the column and the table through their own migration, and the owned scripts create them for a new database.

### 6. Quarantine in the EF Core store (reverses a decision of M10)

[ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies) left quarantine out of the EF Core store because the table belongs to the application's schema. It is built now: the store reads and writes a `quarantine` table with raw SQL, like the outbox, and the adopter adds the table in their migration. A host with `QuarantineRejected` on and no table fails at the first write, not at start. This is weaker than the PostgreSQL store, which creates its own table; the start-time check looks at the transaction type, not at the database. The conformance kit passes on SQL Server and PostgreSQL.

### 7. Who replayed or discarded

`ReplayAsync` and `DiscardAsync` take an actor string that is required and not blank. The store records who, when, and (for a discard) a note, on the quarantine record; the service logs the actor. A replay that still fails records no actor, because nothing was resolved. A second resolve of the same record keeps the first actor. The actor is not authenticated: a service that exposes replay must authenticate and authorise the caller and pass a value it verified. This is a breaking change to two public signatures; nothing has shipped.

Options considered: take the caller from `ICallerContext` (rejected: the quarantine service runs outside a dispatch scope, from tools and endpoints, and a hidden default would record "system" for everything); an optional actor defaulting to null (rejected: an audit trail that is optional is not one).

### 8. Observability gauges are sampled

`sinew.outbox.backlog` and `sinew.outbox.oldest_age` come from a store query (`IOutboxBacklogStore`) that a background sampler runs every `BacklogSampleInterval` (15 s) on an instance that runs the relay; the gauges read the last result. `sinew.consumer.backlog` comes from an optional transport interface (`IBacklogReportingReceiver`), sampled the same way. `sinew.consumer.in_flight` is an up-down counter around the delivery. Without the query or the interface the gauge has no value, not zero, because zero reads as an empty queue.

Options considered: run the query in the gauge callback (rejected: it is synchronous, runs on a collector thread, and its cost would scale with the scrape rate); a metric computed by the relay as it claims (rejected: it sees only its own shards, and nothing when it is a standby). Each sampling instance reports the same number, so the backend must take the maximum; the metric description says so.

The backlog counts rows that are due and not sent. A row that is claimed by a relay and not yet marked sent still counts, and the SQL Server query skips rows locked by an open staging transaction (`READPAST`), so an uncommitted row is never counted.

### 9. The settle span belongs to the transport

The consumer returns a decision and never settles, so a span in the consumer cannot cover the broker call. `TransportActivities.StartSettle` is a public helper that a transport calls around its settle call; it parents the span on the `traceparent` of the delivered message, because the `process` span has ended by then. The in-memory and Storage Queues transports call it. The Service Bus transport (built elsewhere) is not covered and should adopt it. A transport that renames the trace property gets a settle span in a new trace unless it reads its own name.

Saga spans are internal to the saga runtime: one `saga {name}` span per attempt under the `process` span, tagged with the correlation ID, trigger and outcome.

### 10. Baggage is opt-in

`TraceContextOptions.PropagateBaggage` (default off) writes the current activity's baggage into the propagated `baggage` header at staging and direct publish and restores it on the `process` span. It is off because baggage is application data that would reach every consumer, including ones the producer does not know. At most 8 KiB is sent. The header is read from the wire headers first and then from the stored envelope, like `traceparent`.

### 11. Receivers are supervised only if they report their own death

`IFaultReportingReceiver` adds a `Task<Exception> Faulted` to a receiver; the task completes with the exception when the delivery loop dies on its own. The host's `SupervisedReceiver` waits on it, disposes the dead receiver, waits 1 s (doubling to a minute), creates and starts a replacement, and repeats until one runs or the host stops. A first start that fails still fails the host. `ReceiverMonitor` holds the state; `ReceiversHealthCheck` is unhealthy while a receiver is being replaced; `sinew.receiver.restarts` and `sinew.receiver.running` report it.

Options considered: poll the receiver for liveness (rejected: needs a definition of alive that every transport can answer); restart on any failure of the transport call (rejected: the host does not see inside the receiver loop); restart the whole host (the platform's job, and it cannot tell a single dead receiver from a healthy process). A receiver that does not implement the interface is not watched, which is the honest limit: the host cannot see a loop it has no signal from.

Ordering of messages across a restart is the broker's: the dead receiver's unsettled messages return when their lease lapses and the new receiver gets them again, and the inbox absorbs a duplicate.

## Consequences

- Retention is one more writer on the tables the relay and consumers use. A first run on a table with millions of rows is slow and competes with the relay; the guide says to start off peak.
- The store SPI gained two optional interfaces and the transport SPI two. A third-party store or transport written before them compiles and runs; `UseRetention` fails at start on a store without retention.
- The receiver contract gained a behaviour a transport must implement correctly: report a fault only when the loop is dead. A transport that reports a transient error as a fault gets a restart it did not need, with backoff.
- The EF Core store now needs a `quarantine` table where quarantine is used.

## Review items

1. Is one hour the right floor for the inbox window, or should there be no floor?
2. Should replay be able to skip the inbox check, so a replay inside a deleted window can be told apart from a duplicate?
3. Should a restarted receiver be bounded (give up and fail the host after n restarts), so an orchestrator can replace the instance?
4. Is sampling the backlog from every relay instance acceptable, or should one instance be elected?
5. The producer name that a wire profile writes is not shown on the producing span. Is an additive member on `IWireProfile` wanted?
6. Not verified: any real broker, a SQL Server edition other than LocalDB, a delete run against a table of millions of rows, the fault path of the Storage Queues receiver, Native AOT of the new code.

## Risks accepted and how each is mitigated

Accepted on 2026-12-07. 
| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| Retention deletes data permanently | Nothing is deleted unless configured, except expired receipts that a claim already ignores. The inbox window has a one-hour minimum checked at host start, and the conformance kit tests that nothing inside the window is deleted, including the boundary and an open transaction. Deletes are bounded per cycle and skip locked rows, so several instances cannot collide | A window shorter than the broker's redelivery horizon lets a duplicate run. The guide says to size it above the longest redelivery delay |
| Replay after retention can rerun a message whose inbox record was deleted | The guide says to replay inside the window. Replay goes through the inbox on purpose, so the dedupe check still protects a replay inside the window | A replay outside the window may run the handler again. Whether replay should skip the inbox check is review item 2 and needs a product decision |
| The replay actor is recorded, not authenticated | The service requires a non-blank actor and logs it. The application owns the caller's identity, so authenticating belongs to the layer that has the user; doing it in the store layer would couple it to one identity system | Treat the actor as an audit note, not proof |
| A row sent before `sent_at` existed is deleted slightly early | It is counted from `due_at`, which is earlier than the true send time by the relay delay. Only rows older than the configured age are affected, and an upgrade test covers it | At most the relay delay of early deletion for rows from before the upgrade |
| A retention delete next to an in-flight inbox record on SQL Server | The duplicate check takes an application lock on the key, so the delete does not wait. A key-range lock did make it wait, and it also made unrelated keys of one consumer wait for each other | Store test on SQL Server 2022 in a container |
| A store or transport that cannot report backlog gives no gauge value | The absence is the honest value: reporting zero would hide a failure. The docs say to use the maximum across instances | Dashboards must treat a missing value as unknown |
| A receiver that faults is restarted for ever | Backoff doubles up to a maximum and resets after a healthy period, the health check shows the state, and a failed first start still fails the host so a bad configuration is not hidden | No give-up count exists. Alert on `sinew.receiver.restarts` |
