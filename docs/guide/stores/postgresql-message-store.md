---
title: PostgreSQL message store
description: Open, register and use Sinew.Store.PostgreSql, the Npgsql message store, and how its guarantees map to SQL.
type: guide
area: durability
verified: 5457b84
---

# PostgreSQL message store

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6 in Docker (Testcontainers). Not verified: other PostgreSQL versions, standbys, prepared transactions, managed services, throughput. Decision records: [ADR M2](/adr/M2-outbox-ordering), [ADR M15](/adr/M15-sql-assets).
:::

`Sinew.Store.PostgreSql` is the message store on PostgreSQL, through Npgsql. Outbox rows, inbox records, saga state and relay leases live in your service's database and commit in your transaction. The [PostgreSQL overview](/guide/stores/postgresql) says where it fits and what is not built. The store contract is on [message store contract](/guide/stores/message-store).

## Prerequisites

- `Sinew.Store.PostgreSql`, `Sinew.Messaging` and an `NpgsqlDataSource` for your database.
- A role that can create the schema and tables, and for the service a role with `SELECT`, `INSERT`, `UPDATE`, `DELETE` and the right to use the sequence. [Create the database and tables](/guide/stores/first-start) has the grants, a recipe for the first start and the reasons for two roles.

## Open the store

<<< @/../tests/Sinew.Store.PostgreSql.Tests/PostgreSqlSamples.cs#open-store{csharp}

`PostgreSqlSchema.EnsureAsync` creates the schema, tables and indexes if they do not exist and records the schema version. It takes an advisory lock, so several instances can start at once. It refuses to run against a database whose recorded version is newer than the package supports, or older than 3 (versions 1 and 2 were layouts no release used; drop the schema and start again). `PostgreSqlSchema.Script(schema)` returns the same idempotent SQL for review or for a migration tool; the script for the default schema is committed as `scripts/sql/postgresql-store.sql`. A schema belongs to one store: the call refuses a schema that the EF Core store has already used, so give each store its own schema name. The schema name must be a plain identifier; anything else throws.

The package takes an `NpgsqlDataSource`, so connection string, pooling, TLS and authentication are yours. Time is read from the `TimeProvider` you pass and sent to PostgreSQL as a parameter; the store never calls `now()` for decisions.

## Commit with your own writes

`PostgreSqlMessageStore.BeginTransactionAsync` opens its own connection and transaction. To commit staged messages with business data you already write, join your transaction instead:

<<< @/../tests/Sinew.Store.PostgreSql.Tests/PostgreSqlSamples.cs#join-transaction{csharp}

A joined transaction never commits or rolls back on its own. To make `PublishAsync` stage events in it, pass it to `StoreTransactionAccessor.Use` ([publishing integration events](/guide/messaging/publishing-integration-events)).

## Register with the messaging builder

`services.AddSinewMessaging(m => m.UsePostgreSql(dataSource))` registers the store as `IMessageStore` and as `PostgreSqlMessageStore` (which `Join` needs). Pass `store => store.Schema = "..."` to change the schema. An overload takes a `Func<IServiceProvider, NpgsqlDataSource>` instead of a data source. The container does not dispose a data source you pass in. Run `PostgreSqlSchema.EnsureAsync` at start yourself; registration does not create tables. A handler of a `MessageConsumer` gets a `PostgreSqlStoreTransaction` as `context.Transaction`, which exposes `Connection` and `Transaction` for the same purpose.

## Tables

| Table | Purpose |
|---|---|
| `outbox` | One row per staged message: identity, shard, destination, stored envelope, payload and its hash, due time, status, claim owner, fencing token and expiry, attempts, last error. Unique on `(tenant, message_id)` and on `sequence`; a partial index on `(shard, sequence)` for rows not yet sent. `sequence` is NULL until the staging transaction commits; a deferred trigger draws it then (see Ordering below). |
| `inbox` | Primary key `(tenant, consumer, message_id)` with the payload hash. The key is the dedupe check. |
| `saga` | Primary key `(tenant, saga_type, correlation_id)`, with version, status, state bytes, recent message IDs, timeout ID and generation, completion and purge times. |
| `receipt` | Idempotency receipts: primary key `(tenant, scope, key)`, request hash, stored result and expiry. |
| `quarantine` | Messages a consumer with `QuarantineRejected` parked, and outbox rows the relay parked, with the status and who resolved them. |
| `recurring` | One row per recurring schedule name: schedule, next due time and a version used as a compare-and-set token. |
| `lease` | One row per resource with owner, fencing token and expiry. |
| `schema_version` | The applied schema version, and the row that records which store owns the schema. |

Sent outbox rows stay in the table unless you turn on [retention](/guide/messaging/retention), which also deletes inbox and resolved quarantine records and expired receipts.

## How the guarantees map to SQL

- **Ordering.** The outbox `sequence` is drawn at commit, not at insert. A deferred constraint trigger takes a transaction-scoped advisory lock, draws the sequence values for the transaction's rows and releases the lock when the transaction ends. Sequence order is therefore commit order, and the relay never claims a row before every row with a lower sequence is visible. The cost is that staging transactions commit one at a time. Transactions that stage nothing are unaffected. No throughput figure is published here. Do not disable the trigger or stage under `session_replication_role = replica`; the claim throws on a row without a sequence. Reasoning, alternatives, the measurement conditions and limits (deferred constraints, prepared transactions, standbys) are in [ADR M2](/adr/M2-outbox-ordering).
- **Claim.** One statement selects due rows of a shard in sequence order with `FOR UPDATE SKIP LOCKED` and updates them with the owner, fence and expiry. A row another worker holds is skipped, never waited for, so two relays never block each other and never claim the same row. A row claimed under an older fence, or whose claim expired, is claimable.
- **Fencing.** Mark-sent and release match `claim_fence = @fence`. The relay calls the overloads that take the claimed rows and matches them by `sequence` as well, so another tenant's row with the same message ID is never touched; the message-ID overloads match on message ID and fence alone. A relay that lost its lease updates nothing and sees a short count.
- **Inbox.** `INSERT ... ON CONFLICT DO NOTHING`. A concurrent insert of the same key waits for the first transaction; if it rolled back the second inserts, if it committed the second reads the stored hash and reports duplicate or id-conflict.
- **Saga.** Insert uses `ON CONFLICT DO NOTHING`; update is `WHERE version = @expected`. A second writer waits on the row lock, finds the version changed and gets zero rows, which becomes a `SagaConflictException` without aborting the transaction.
- **Leases.** One upsert increments the fence only when the existing lease has expired.

## Tests

The store conformance kit and PostgreSQL-specific cases run against PostgreSQL 17.6 in a Docker container started by Testcontainers (image tag `postgres:17.6-alpine`, pinned in `PostgresFixture`). Each test uses its own schema. They are tagged `Category=Integration` and need a running Docker daemon. To skip them:

```powershell
dotnet test --solution Sinew.slnx -c Release --filter-not-trait "Category=Integration"
```

The PostgreSQL-specific cases cover concurrent idempotent schema creation, identifier validation, claims that skip locked rows, eight concurrent claimers, a relay that dies after sending and is replaced on a new connection, transport failures with attempt counts, two relays on separate connections, joined transactions, two concurrent transactions of one key that commit in the opposite order of staging, eight stagers against a claiming relay, opposite-shard staging without deadlock, a disabled sequence trigger, a version 1 database, and the consumer inbox handling a resent message once.

## Troubleshooting

- `EnsureAsync` fails with `42501`: the role may not create a schema. It needs that right even when the schema exists, so run it with the migration role only.
- `EnsureAsync` refuses a schema: it holds a newer version, a pre-release version (1 or 2), or the EF Core store's owner row. Use another schema name or drop the development schema.
- The claim throws on a row without a sequence: the sequence trigger was disabled or `session_replication_role = replica` was set. Re-enable the trigger.
- A joined transaction stages nothing visible: commit your own transaction, the store never does.

## Related

- [Message store contract](/guide/stores/message-store)
- [Message store schema](/design/message-store-schema)
- [Retention](/guide/messaging/retention)

## Not built yet

- CDC relay mode, signal wake-up, row-level security for shared tenancy, partitioning.
- Migrations beyond the idempotent create script (the schema version is 3; versions 1 and 2 were development layouts and have no upgrade).
- Other databases. SQL Server is supported through the [EF Core store](/guide/stores/entity-framework-core); Cosmos DB has a [store of its own](/guide/stores/cosmos-db); DynamoDB is [not built](/guide/stores/other-stores).
