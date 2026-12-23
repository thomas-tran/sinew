---
title: "M4: The EF Core store joins the application's SaveChanges and orders the outbox at commit"
description: Decision for an EF Core store that joins the application SaveChanges and orders the outbox at commit.
type: design
area: durability
verified: 0e051d9
---

# M4: The EF Core store joins the application's SaveChanges and orders the outbox at commit

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6 and SQL Server (LocalDB, and the 2022 Linux container in CI). Not verified: Azure SQL, availability groups and standbys, throughput. Not built: enlisting a second `DbContext`, per-tenant contexts, Native AOT.
:::

**Status:** Accepted by the product owner on 2026-12-06; implemented · **Roadmap:** 3.3 · **Scope:** `Sinew.Store.EntityFrameworkCore` (SQL Server and PostgreSQL), the schema script, the tests and the sample

## Context

[M1](./M1-dispatcher-to-outbox) made `PublishAsync` stage into a store transaction that the application makes current with `StoreTransactionAccessor.Use`. [M2](./M2-outbox-ordering) set the invariant every store must meet: sequence order equals commit order within one outbox. The PostgreSQL store (ADO.NET) meets it with a deferred trigger. The EF Core store has to do four things the ADO.NET store does not:

1. Join the application's `DbContext`, so the outbox row is saved by the same `SaveChanges` as the business rows.
2. Work on SQL Server, which has no deferred trigger.
3. Keep EF Core's own behaviour (execution strategies, connection ownership, change tracking) intact, because the application owns the context.
4. Answer how the tables get created when the application uses EF Core migrations.

IDs are opaque strings end to end (the interop requirement, `docs/engineering/interop-adoption.md`, SG-01/02). The schema therefore stores `message_id` as text (`nvarchar(128)` on SQL Server, `text` on PostgreSQL), not `uuid`. The conversion between the SPI's `Guid` and the key text is in one class (`MessageIds`), so changing the SPI to strings changes that class and the column lengths, not the model. Correlation and causation IDs are not columns: they live inside the stored envelope. `saga.correlation_id` was already text.

## Decision

### 1. Joining the application's transaction

`store.Join(db)` returns an `EfCoreStoreTransaction<TContext>` over the application's context. The application passes it to `StoreTransactionAccessor.Use`, so `PublishAsync` is unchanged (M1). Staging adds an `OutboxRow` entity to the change tracker and writes nothing. The row is inserted by the application's next `SaveChanges`, in the transaction EF Core opens for it (or the one the application began), together with the business rows. If `SaveChanges` fails or the transaction rolls back, the row is not written.

The joined object never commits, rolls back or disposes anything. Operations that must act immediately (inbox record, saga write, cancel) need the application's transaction to be open and fail with a message if it is not.

Every other store operation (claims, mark sent, leases, purge, and the consumer's own transactions) runs on a connection from a context resolved in a scope of its own. It uses raw SQL with typed parameters, not LINQ: EF Core's retrying execution strategy refuses a user-started transaction unless all of it runs inside one delegate, and a store transaction is held open across calls.

### 2. Commit order, per provider

| | PostgreSQL | SQL Server |
|---|---|---|
| Mechanism | The M2 deferred constraint trigger and transaction-scoped advisory lock, rewritten to number all unsequenced rows of the transaction on its first firing. | A step the client runs just before COMMIT: `sp_getapplock` (exclusive, owner `Transaction`), `sp_sequence_get_range`, then one `UPDATE` that sets the values in staging order. |
| Where it runs | Inside the server, at commit. Works for any client. | In the process, from a `DbTransactionInterceptor` (`TransactionCommitting`). Works only for transactions that commit through a context configured with `UseSinewMessaging()`. |
| Lock release | When the transaction ends, after it is visible. | The same: the application lock is owned by the transaction. |
| Relay side | The claim never sees a committed row without a sequence. | The claim takes the same application lock in shared mode for the length of its statement, so it does not read while a commit is in flight. |

Options considered for SQL Server:

| # | Option | Verdict |
|---|---|---|
| A | `IDENTITY` or a sequence drawn at insert | Rejected. The same inversion as M2: A draws 1, B draws 2, B commits first. Allocation order is not commit order. |
| B | A trigger on INSERT that takes the lock | Rejected. An `AFTER INSERT` trigger fires at the statement, not at commit, so the lock would be held for the whole business transaction. That is option D of M2 (the counter row) with its deadlocks. |
| C | Relay-side hold-back with a timeout | Rejected for the reason M2 gives for its option C: a guarantee that depends on a timeout is not a guarantee. |
| D | **Pre-commit step under an application lock held until the transaction ends** | **Chosen.** |
| E | Change data capture or the transaction log | Not built. Same status as logical decoding in M2. |

Why D is sound, and where the argument stops:

1. The lock is exclusive and owned by the transaction, so SQL Server releases it when the transaction ends. The next stager gets it only after the previous stager's rows are committed and visible, and draws a higher value.
2. A claim holds the lock in shared mode while it selects. It cannot start between a stager's draw and that stager's commit. Without this, the claim could read the rows of a later stager that is already visible while an earlier stager still holds its draw.
3. A transaction that rolls back after the step leaves a gap. The relay does not need contiguity.
4. **The soundness depends on the client running the step.** A write that reaches the table without it (a script, a bulk copy, another client that does not use `UseSinewMessaging()`) leaves rows with a NULL sequence. The claim throws and says so, instead of skipping the row. The PostgreSQL trigger has no such gap.
5. This comes from reading the SQL Server documentation and from tests. It is not a formal proof.

Consequences that follow from how EF Core saves:

- **EF Core inserts a batch sorted by primary key, not in the order rows were added.** Two messages of one unit of work with one ordering key would reach the table in ID order. Each row carries a `stage_ordinal` from a process-wide counter. Both providers assign sequence values in `stage_ordinal` order, so the order within a unit of work is the staging order.
- **EF Core runs a `SaveChanges` that issues one command without a transaction.** Then there is no COMMIT to hook. `Join` sets `AutoTransactionBehavior.Always` on SQL Server for that context instance, so every save has a transaction. `Join` also refuses a context without `UseSinewMessaging()` on SQL Server, before any row is staged.
- **Large units of work.** The step runs in chunks of 500 rows (three parameters per row stays far under the 2,100 limit). The application lock is re-entrant, so each chunk asks again.

### 3. Schema and migrations

Options:

| # | Option | Verdict |
|---|---|---|
| A | The model maps the tables and EF Core migrations create them | Rejected. A migration cannot express the trigger, the filtered unique index, the sequence object or the collation per column, and a model snapshot that drifts from the real DDL fails silently. |
| B | Tables only outside the model | Rejected. The application's `SaveChanges` could not insert the outbox row. |
| C | **The model maps the tables and excludes them from migrations (`ExcludeFromMigrations`); a script owned by the store creates them.** The script is idempotent, runs through `EfCoreSchema.EnsureAsync` at start-up or as `migrationBuilder.Sql(EfCoreSchema.Script(...))` inside a migration, and records a version in `schema_version`. | **Chosen.** |

`EnsureAsync` takes a schema lock (`pg_advisory_xact_lock`, or `sp_getapplock` on SQL Server) so several instances can start at once, and refuses a database whose version is newer than the code. The script is the only definition of the DDL, and a test reads every mapped column of every table so the model cannot drift from it. The application may keep the tables in any schema (`AddSinewMessaging("name")`); the name is validated as a plain identifier because it goes into SQL text.

### 4. Provider-specific SQL

Only where EF Core cannot express the statement: the claim (`FOR UPDATE SKIP LOCKED` with `RETURNING` on PostgreSQL; `UPDLOCK, READPAST, ROWLOCK` with `OUTPUT` on SQL Server), fenced lease acquisition, insert-if-absent for inbox and saga rows, the sequence assignment, and the DDL. Everything else is shared SQL with typed parameters in `StoreDialect`.

### 5. SQL Server key columns

Keys that are compared for equality (message ID, tenant, consumer, saga type, correlation ID, lease resource) use `COLLATE Latin1_General_100_BIN2`, because the default collation of most SQL Server databases is case-insensitive and `Order-1` and `order-1` must be different keys, as they are on PostgreSQL. A test pins this. Lengths: message ID 128 (broker IDs run to 128 characters), tenant 128, consumer, saga type, correlation ID and resource 256. Inbox and saga primary keys are non-clustered, because their keys can exceed the 900 bytes a clustered key allows (the limit for a non-clustered key is 1,700 bytes). Payloads are `varbinary(max)`; payload size has no store-side limit beyond SQL Server's.

### 6. The context a handler is given (2026-12-23)

**Proposed by the implementer, not yet reviewed.**

The migration trials found that a `DbContext` injected into a handler of the consumer host was not the context of the message's transaction. Its writes committed on a connection of their own, so a delivery that failed after the save wrote twice, with no error.

| | Option | Verdict |
|---|---|---|
| A | An analyzer that warns about a `DbContext` in a handler's constructor | Rejected. It misses the usual case, a repository that takes the context, and warns about handlers that only read. |
| B | Give the injected context the transaction's connection (`SetDbConnection`, `UseTransaction`) | Rejected. A pooled context would go back to the pool with a connection that is not its own, and two change trackers would work on one transaction. |
| C | **Run the handler in the DI scope the transaction already lives in** | Chosen. The injected context is the transaction's own instance, however it was registered: plain, pooled or behind an interface. |

The transaction offers its scope through the optional interface `IScopedStoreTransaction`; `EventDelivery` and `BatchDelivery` use it when it is there. The scope then ends after the commit and not before it.

It is an option, `ShareContextWithHandlers`, and off by default. Sharing changes when a handler's writes commit, and a context with a retrying execution strategy refuses to save inside the open transaction, so turning it on for a 1.0 application could break it. The recommendation is to turn it on by default in 2.0.

## Consequences

- The application gets one transaction for business rows and events with no store-specific transaction code beyond `Use(store.Join(db))`.
- On SQL Server a stager holds the application lock from its pre-commit step to the end of its commit, as on PostgreSQL. Staging transactions serialize on that window. **This was not measured on SQL Server**, and the PostgreSQL numbers in M2 do not transfer. No benchmark was run for this ADR.
- The staged row costs one extra update (the sequence), as in M2.
- `UseSinewMessaging()` is required on SQL Server and accepted on PostgreSQL. Services should call it for both so a change of database is one line.
- The store's own writes run outside the application's execution strategy. A transient failure in a claim or a mark-sent fails that call; the relay retries on its next cycle.

## Limits

- **SQL Server ordering depends on the client running the pre-commit step** (decision 2, point 4). A transaction that does not commit through an intercepted context is not ordered. The failure is loud (claim throws), not silent.
- **Raw `DbTransaction` and `TransactionScope`.** A unit of work that commits through a transaction the interceptor does not see is not covered. Not tested.
- **Hot standby, availability groups and failover.** Not tested on either provider. The M2 reasoning for a PostgreSQL standby applies unchanged and is also untested.
- **Prepared transactions** (PostgreSQL) hold the commit lock until `COMMIT PREPARED`. Do not stage in them. Same as M2.
- **Application lock timeout.** 30 seconds, then the stager or the claim fails with a message that names the lock. A commit slower than that, for any reason, fails other stagers.
- **Deadlocks with an application's own locks.** The lock is taken last, at commit. A transaction that waits for a row lock that another holds while that other waits for this lock deadlocks, and SQL Server picks a victim. Possible only if the application's locking order puts rows behind the commit window; not seen in tests.
- **Time zones.** Timestamps are stored as UTC (`timestamptz`, `datetimeoffset`).
- **Not trim- or AOT-safe.** EF Core is not. The package sets `IsAotCompatible` to false.
- **Provider versions.** PostgreSQL 17.6 (container). SQL Server: LocalDB (SQL Server 2022 engine) only; see below.

## Process note

The conformance kit existed before this work and was written first. The EF Core-specific tests (joined transactions, schema, ordering within a unit) were written after the implementation, not before it, so the TDD order was not kept for them. To make up for it, the SQL Server sequence step was mutation-checked: with the step's `UPDATE` disabled, the conformance and joined tests fail. Two defects were found by tests only after the first implementation (EF Core's key-sorted batch insert, and single-command saves that have no transaction); both have tests now.

## What was verified

- The whole conformance kit (CK-S01 to CK-S19) passes, in two forms each: the store's own transactions ("owned") and the joined form (the kit's staging goes through a `DbContext` and `SaveChanges`). PostgreSQL 17.6 in a container, SQL Server on LocalDB.
- Joined-transaction tests on both providers: commit together, rollback discards both, a failing business save leaves no message, staging order within a unit, cancel before save, the synchronous `SaveChanges` path, concurrent units claimed in commit order, lease-loss takeover, key case sensitivity, and the loud failure for a NULL sequence.
- Schema tests on both providers: concurrent `EnsureAsync`, the script alone is idempotent, the model reads every column, a newer version is refused, an unmapped context fails with a hint.
- The full test project (142 tests) passes on net10.0 and net11.0, and again on net10.0 with `READ_COMMITTED_SNAPSHOT` on in the SQL Server database (`SINEW_TEST_SQLSERVER_RCSI=1`), which is how Azure SQL Database runs by default.
- `samples/EfCoreShop` runs under both providers (place order, relay delivers, inventory reserves once, no resend, refused order stages nothing).

Not verified: SQL Server editions other than LocalDB and the 2022 Linux container (the container path runs in CI on Ubuntu since 2026-12-07, after the owner accepted the licence terms), Azure SQL, availability groups and standbys, production-scale throughput on either provider, PostgreSQL versions other than 17.6. Whether the repository's CI should run SQL Server, and from which source, is a maintainer decision about the licence terms (the image runs only with `ACCEPT_EULA=Y`); until then the SQL Server tests skip with a message when `SINEW_TEST_SQLSERVER` is not set.
