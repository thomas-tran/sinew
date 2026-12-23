---
title: EF Core message store
description: Use Sinew.Store.EntityFrameworkCore to commit outbox rows with your DbContext changes on SQL Server or PostgreSQL.
type: guide
area: durability
verified: 5457b84
---

# EF Core message store

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6 in Docker and SQL Server 2022 on LocalDB (also with READ_COMMITTED_SNAPSHOT on net10.0). Not verified: Azure SQL, availability groups and standbys, SQL Server editions other than LocalDB, throughput, Native AOT (EF Core does not support it). Decision records: [ADR M4](/adr/M4-efcore-store), [ADR M15](/adr/M15-sql-assets).
:::

`Sinew.Store.EntityFrameworkCore` is the message store over your own `DbContext`, on SQL Server or PostgreSQL. Your handler adds entities as usual and publishes an event; one `SaveChangesAsync` writes the business rows and the outbox row in one database transaction. The store contract is on [message store contract](/guide/stores/message-store). The design is in [ADR M4](/adr/M4-efcore-store).

Use it when the service already uses EF Core. If you write SQL yourself on PostgreSQL, the [PostgreSQL message store](/guide/stores/postgresql-message-store) does the same without EF Core.

The package is not trim-safe and not Native AOT compatible, because EF Core is not.

## Prerequisites

- The `Sinew.Messaging` and `Sinew.Store.EntityFrameworkCore` packages, and an EF Core provider for SQL Server (`Microsoft.EntityFrameworkCore.SqlServer`) or PostgreSQL (Npgsql).
- A database you can create a schema in, or a migration pipeline that runs the script below.

## Map the tables into your model

`AddSinewMessaging` maps the outbox, inbox, quarantine, saga, receipt, recurring schedule and lease tables into your context, so your `SaveChanges` can insert outbox rows. The tables are excluded from EF Core migrations; see [create the tables](#create-the-tables).

<<< @/../samples/EfCoreShop/ShopDb.cs#shop-db{csharp}

The schema name must start with a letter or underscore, contain only letters, digits and underscores, and be at most 63 characters. Anything else throws, because the name goes into SQL text.

## Configure the context

<<< @/../tests/Sinew.Store.EntityFrameworkCore.Tests/EfCoreSamples.cs#options{csharp}

`UseSinewMessaging()` is required on SQL Server and accepted on PostgreSQL. Call it for both, so changing database is one line. On SQL Server it lets the context's transactions number staged messages just before COMMIT (see [ordering](#ordering)). `Join` throws if it is missing, before any row is staged. On SQL Server `Join` also sets the context's `Database.AutoTransactionBehavior` to `Always`, so every `SaveChanges` runs in a transaction and the numbering step has a commit to attach to.

## Register the store

<<< @/../samples/EfCoreShop/ShopServices.cs#register-shop{csharp}

`UseEntityFrameworkCore<TContext>()` registers the store as `IMessageStore` and as `EfCoreMessageStore<TContext>` (which `Join` needs). The store resolves its own `TContext` in a scope per operation, so your connection string, pooling and interceptors apply to it. Registration does not create tables.

## Publish in the same SaveChanges as your changes

<<< @/../samples/EfCoreShop/Orders.cs#place-order-handler{csharp}

`store.Join(db)` returns a transaction view over the context. Passing it to `StoreTransactionAccessor.Use` makes `PublishAsync` stage into it ([publishing integration events](/guide/messaging/publishing-integration-events)). Staging adds an entity to the change tracker and writes nothing. The next `SaveChangesAsync` inserts it with the business rows. If the save fails, or you roll back a transaction you began yourself, no message exists. The joined object never commits, rolls back or disposes anything.

Two things to know:

- **Operations that act immediately need an open transaction.** Recording an inbox entry or writing a saga through a joined transaction runs SQL at once, so it throws when the context has no transaction open. Staging, and cancelling a message that has not been saved yet, work without one.
- **Order within one save.** EF Core inserts a batch sorted by primary key, not in the order you added rows. The store keeps the order in which you published: two events of one unit of work with the same ordering key are numbered in staging order.

## Consume with the same context

<<< @/../samples/EfCoreShop/Inventory.cs#inventory-consumer{csharp}

A `MessageConsumer` handler receives an `EfCoreStoreTransaction<TContext>` as `context.Transaction`. Its `Context` property is a context with the database transaction already open. What you save through it commits with the inbox record, so a redelivered message is skipped before your handler runs and the reservation is written once.

This needs a context without a retrying execution strategy. EF Core refuses reads and saves through a context that has `EnableRetryOnFailure` while a transaction it did not start inside the strategy is open, and the store holds this transaction open across calls, so such a `SaveChangesAsync` throws `InvalidOperationException`. The store itself is not affected, because it writes with raw SQL. Give the store a context type that is configured without the retry strategy, or write the handler's data with ADO.NET commands on `Context.Database.GetDbConnection()` and the current transaction.

### Inject the context into the handler

With the [consumer host](/guide/messaging/consumer-host) a handler is a class, and it usually gets its `DbContext`, or a repository that has one, by injection. Turn on `ShareContextWithHandlers` so that this is the context of the message's transaction:

<<< @/../tests/Sinew.Store.EntityFrameworkCore.Tests/EfCoreSamples.cs#share-context{csharp}

The host then runs the handler in the DI scope of the store transaction. What an `IEventHandler<T>` or `IBatchHandler<T>` saves commits with the inbox record and the events it publishes, or not at all.

::: warning The option is off by default
Without it the injected context is a different instance with a connection of its own. Its `SaveChangesAsync` commits at once, so when the delivery fails later and is repeated, the write happens twice, with no error. The default keeps the behaviour of 1.0. Turn the option on in a new application, or write through `((EfCoreStoreTransaction<TContext>)transactions.Current!).Context`.
:::

Before you turn it on in an existing application, check three things:

- The context has no retrying execution strategy, for the reason above. Handlers that saved through their own context until now start to throw.
- A handler that must keep a write when the message fails, such as an attempt log, needs a context from a scope it creates itself.
- Handlers of one event that run in [parallel](/guide/handlers/events) get a scope each, as before, and their contexts are outside the transaction. Use the sequential strategy, which is the default.

## Create the tables

The tables carry things EF Core cannot put in a model: a trigger on PostgreSQL, a sequence object and filtered indexes on SQL Server, binary collations on key columns. The model therefore maps them but excludes them from migrations, and the package owns the DDL. Pick one:

**At start-up.** `EfCoreSchema.EnsureAsync` runs the script, records the schema version and refuses a database whose version is newer than the package knows. It also refuses a schema that the PostgreSQL ADO.NET store (`Sinew.Store.PostgreSql`) has used, because the two stores share the default schema name and the trigger name but not the layout; give each its own schema. It takes a lock, so several instances can start at once.

<<< @/../samples/EfCoreShop/ShopDb.cs#create-schema{csharp}

The sample also creates the database and applies the migrations of the business tables. [Create the database and tables](/guide/stores/first-start) explains it, and why production should run it from a deployment step.

**Inside a migration.** `EfCoreSchema.Script(provider, schema)` returns the same idempotent SQL. Put it in a migration so your pipeline applies it with the rest. It does not record the schema version; `EnsureAsync` does:

<<< @/../tests/Sinew.Store.EntityFrameworkCore.Tests/EfCoreSamples.cs#migration{csharp}

Do not rely on `EnsureCreated` or `dotnet ef migrations add` for these tables: neither produces the trigger, sequence or indexes the store depends on. The tests read every mapped column of every table, so the model and the script cannot drift apart unnoticed.

The schema version is 1 (`EfCoreSchema.CurrentVersion`). The script for the default schema is committed for review as `scripts/sql/efcore-postgresql.sql` and `scripts/sql/efcore-sqlserver.sql`; [message store schema](/design/message-store-schema) says how they are checked.

**Upgrading from 1.0.0.** Later versions add the tables `receipt` and `recurring` without a new schema version. `EnsureAsync` creates them at the next start. If a migration creates your tables, add a new migration that runs `EfCoreSchema.Script` again; it changes only what is missing. If the application runs under a role of its own, grant that role the same rights on the two new tables. An application that uses neither [idempotency receipts](/guide/durability/idempotency-receipts) nor [recurring schedules](/guide/messaging/scheduling#recurring-messages) keeps working without them.

## Ordering

The relay sends rows in `sequence` order, and the store's rule is that sequence order is commit order ([ADR M2](/adr/M2-outbox-ordering)). The two providers get there differently.

| | PostgreSQL | SQL Server |
|---|---|---|
| Where the sequence is drawn | A deferred trigger at commit, under a transaction-scoped advisory lock | A step the process runs just before COMMIT, under an exclusive application lock (`sp_getapplock`) |
| Who must take part | Any client | Only transactions committed through a context that has `UseSinewMessaging()` |
| A write that bypasses it | Cannot happen unless the trigger is disabled | Leaves a row with no sequence |
| What the claim does with such a row | Throws and names the cause | Throws and names the cause |

On SQL Server the claim takes the same application lock in shared mode for the length of its statement, so it never reads while a commit is in flight. The lock times out after 30 seconds, and the stager or claim then fails with a message that names it.

Limits that follow:

- Staging transactions serialize on their commit window, as in M2. The cost was measured on PostgreSQL for the ADO.NET store only. **It has not been measured on SQL Server or for the EF Core store.**
- On SQL Server, a transaction that commits without passing through the interceptor (a raw `DbTransaction`, `TransactionScope`, a script) is not ordered. These were not tested.
- Availability groups, standbys and failover were not tested on either provider.
- A claim reads the ready rows of its shard in sequence order, and a row scheduled for later is one of them, so the cost of a claim grows with the number of scheduled rows that sit ahead of the due ones. On SQL Server 2022 in a container on a developer machine, a claim took about 0.3 seconds to skip 100,000 scheduled rows. A covering index (`INCLUDE (due_at, claim_fence, claim_until)`) cut that by roughly half in a noisy run, which was not enough to change the schema for. The PostgreSQL stores use the same index and query shape and were not measured. A system that schedules far more than that ahead of time needs a measurement of its own.
- On SQL Server the primary keys of `inbox`, `saga` and `receipt` are nonclustered, because their keys can pass the 900 bytes a clustered index allows. Those tables are heaps. A heap gives back no space to the database for rows deleted by retention until the table is rebuilt (`ALTER TABLE ... REBUILD`), though later inserts reuse it. This was not measured.

## Tables and key columns

| Table | Key | Notes |
|---|---|---|
| `outbox` | `(tenant, message_id)` | `sequence` is NULL until commit and unique when set. `sent_at` is set when the relay marks a row sent. Rows stay after sending unless [retention](/guide/messaging/retention) is on. |
| `inbox` | `(tenant, consumer, message_id)` | The key is the dedupe check. |
| `saga` | `(tenant, saga_type, correlation_id)` | Version, state bytes, recent message IDs as a JSON array, timeout. |
| `quarantine` | `quarantine_id` | Rejected messages kept for replay, with who resolved them. In the schema script and the model; rows are written only by consumers with `QuarantineRejected` on and by a relay with `UnreadableRows` set to `Quarantine`. |
| `receipt` | `(tenant, scope, receipt_key)` | [Idempotency receipts](/guide/durability/idempotency-receipts): request hash, stored result, expiry. On SQL Server the key columns hold 128, 450 and 256 characters. |
| `recurring` | `name` | One row per [recurring schedule](/guide/messaging/scheduling#recurring-messages): schedule, next due time, version. |
| `lease` | `resource` | Owner, fencing token, expiry. |
| `schema_version` | `component` | The applied version, and the owner row that records which store uses the schema. |

Message IDs are text, not `uuid` or `uniqueidentifier`, because IDs are opaque strings on the wire. On SQL Server `message_id` is `nvarchar(128)`, which fits broker IDs. Key columns use `Latin1_General_100_BIN2`, so `Order-1` and `order-1` are different keys, as on PostgreSQL. Inbox, saga and receipt primary keys are non-clustered because their keys can exceed the 900-byte clustered limit.

## Database permissions

The login that creates the tables (with `EnsureAsync` or a migration) needs the rights to create a schema, tables, indexes, and on SQL Server a sequence. The login the application runs as needs `SELECT`, `INSERT`, `UPDATE` and `DELETE` on the tables above. On SQL Server it also needs `UPDATE` on the `outbox_sequence` object, which `sp_sequence_get_range` requires. Do not run `EnsureAsync` with the login of the application: it runs the creation script each time, also when the tables exist. That was tested on the PostgreSQL ADO.NET store, which is refused, and not on this store.

## Behaviour to know about

- **Execution strategies.** The store's own writes use raw SQL on a connection from a context of its own, outside your retry strategy. A transient failure in a claim or a mark-sent fails that call, and the relay retries on its next cycle. Your `SaveChangesAsync` keeps your strategy. Inside a consumer handler the owned context cannot use a retrying strategy for its own saves (see [consume with the same context](#consume-with-the-same-context)).
- **Settling claimed rows.** The relay marks and releases the rows it claimed by `sequence` and fence, so a row of another tenant with the same message ID is never touched. The message-ID overloads of `MarkSentAsync` and `ReleaseOutboxAsync` on this store match on message ID and fence alone.
- **Time.** All decisions use the `TimeProvider` you registered, sent as a parameter. Timestamps are stored in UTC.
- **NOCOUNT (SQL Server).** The store reads the row count of some statements, such as recording an inbox entry or settling outbox rows. A session with `NOCOUNT ON` (a server `user options` setting, a login default or your own `SET`) reports no count, so those statements start with `SET NOCOUNT OFF;`. That setting stays on the connection until it returns to the pool, which only adds row-count messages that your own commands ignore.
- **Providers.** Only Npgsql and SQL Server are accepted. Another provider throws with a message that lists the supported ones.

## Tests

The conformance kit runs against both providers in two forms: the store's own transactions, and the joined form where staging goes through a `DbContext` and `SaveChanges`. More tests cover rollback and commit together, a failing business save, staging order within a unit, concurrent claimers, a relay that loses its lease and is replaced, the schema story, and `samples/EfCoreShop` running end to end on each provider.

PostgreSQL runs in a container started by Testcontainers (`postgres:17.6-alpine`) and needs a Docker daemon.

SQL Server comes from one of two sources:

| Variable | Effect |
|---|---|
| `SINEW_TEST_SQLSERVER` | A connection string to a server you already run (LocalDB, Express, Developer, a container). The tests create a database of their own and drop it at the end. |
| `SINEW_ACCEPT_MSSQL_EULA=Y` | Starts the SQL Server container image. The image runs only with `ACCEPT_EULA=Y`, which is acceptance of the SQL Server licence terms. The repository does not accept them for you: set it only if you have read and accept them. |
| `SINEW_TEST_SQLSERVER_RCSI=1` | With `SINEW_TEST_SQLSERVER`, turns on `READ_COMMITTED_SNAPSHOT` in the test database, as Azure SQL Database has it by default. |

With neither of the first two set, the SQL Server tests are skipped and the skip message says why. They are tagged `Category=Integration`; to leave all database tests out:

```powershell
dotnet test --solution Sinew.slnx -c Release --filter-not-trait "Category=Integration"
```

Verified so far: PostgreSQL 17.6 in a container and SQL Server on LocalDB (the SQL Server 2022 engine), on net10.0 and net11.0, and on net10.0 with `READ_COMMITTED_SNAPSHOT` on. The CI workflow runs the SQL Server tests in the container image on Ubuntu runners; no result of that run is recorded here.

## Run the sample

`samples/EfCoreShop` places an order through a `DbContext`, publishes `OrderPlaced` in the same `SaveChanges`, relays it, and reserves stock once in a consumer. Start a database, then pass a provider and a connection string:

```powershell
dotnet run --project samples/EfCoreShop -- postgres "Host=localhost;Username=postgres;Password=<your password>;Database=postgres"
```

Use `sqlserver` and a SQL Server connection string for the other provider. The relay runs in the same process and the transport is the in-memory one.

## Troubleshooting

- A `Join` call throws before staging: the context options lack `UseSinewMessaging()`. Add it.
- The database reports that `receipt` or `recurring` does not exist: the schema was created by an earlier version. Run `EnsureAsync` or the script again (see [create the tables](#create-the-tables)).
- Recording an inbox entry or saga through a joined transaction throws: open a database transaction on the context first.
- The relay claim throws on a row without a sequence (SQL Server): a commit bypassed the interceptor. Commit through a context with `UseSinewMessaging()`.

## Next steps

- [Message store schema](/design/message-store-schema)
- [SQL Server](/guide/stores/sql-server)
- [Retention](/guide/messaging/retention)

## Not built yet

- CDC relay mode, signal wake-up, row-level security for shared tenancy.
- Enlisting a second `DbContext` in the same transaction, and per-tenant contexts.
- Migrations beyond the idempotent create script.
- Other providers (SQLite, MySQL).
- Savepoints through `IUnitOfWork`, `[Idempotent]` and `dotnet sinew store` commands. Design pages mention them; they are not part of this package.
