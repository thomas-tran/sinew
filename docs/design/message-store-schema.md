---
title: Message store schema
description: The tables the PostgreSQL and EF Core message stores create, how the scripts are built and checked, and the rules for changing them.
type: design
area: durability
verified: 5457b84
---

# Message store schema

::: info Status
Built: the three scripts below, with the PostgreSQL store at version 3 and the EF Core store at version 1, and the guarded upgrade of columns added within a version. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6, SQL Server 2022 on LocalDB and the store conformance kit. Not verified: Azure SQL or any other real cloud database. Not built: partitioning, row-level security, a migration runner and numbered upgrade scripts, a tenant catalog, and stores for DynamoDB and MongoDB. The Cosmos DB store has documents, not tables: see [ADR M21](/adr/M21-cosmos-db-store).
:::

The message store holds what the framework must commit with your business data: outbox rows, inbox records, saga state, quarantine, leases, idempotency receipts and recurring schedules. This page describes the tables as they ship. Choosing a store is covered in [stores](/guide/stores/), and the decision on where the SQL lives is [ADR M15](/adr/M15-sql-assets).

## What ships

Three scripts, one per store and dialect. They are separate on purpose: the two PostgreSQL schemas differ in function (see [the two PostgreSQL schemas differ](#the-two-postgresql-schemas-differ)).

| Store | Package | Dialect | Script in the repository | Version |
|---|---|---|---|---|
| PostgreSQL (Npgsql) | `Sinew.Store.PostgreSql` | PostgreSQL | `scripts/sql/postgresql-store.sql` | 3 |
| EF Core on PostgreSQL | `Sinew.Store.EntityFrameworkCore` | PostgreSQL | `scripts/sql/efcore-postgresql.sql` | 1 |
| EF Core on SQL Server | `Sinew.Store.EntityFrameworkCore` | T-SQL | `scripts/sql/efcore-sqlserver.sql` | 1 |

There is no store, and no schema, for DynamoDB or MongoDB. The Cosmos DB store is described in [ADR M21](/adr/M21-cosmos-db-store).

## Tables

| Table | PostgreSQL store | EF Core stores | Purpose |
|---|---|---|---|
| `schema_version` | yes | yes | One row per component: the applied version, and the owner row (see below) |
| `outbox` | yes | yes | One row per staged message. `sequence` is NULL until the staging transaction commits |
| `inbox` | yes | yes | Primary key `(tenant, consumer, message_id)`, which is the dedupe check |
| `saga` | yes | yes | Primary key `(tenant, saga_type, correlation_id)` |
| `quarantine` | yes | yes | Refused messages parked for replay, and damaged outbox rows the relay parked, with who resolved them and when |
| `lease` | yes | yes | One row per resource, with owner, fencing token and expiry |
| `receipt` | yes | yes | Idempotency receipts, keyed by tenant, scope and key. The key column is `key` in the PostgreSQL store and `receipt_key` in the EF Core stores |
| `recurring` | yes | yes | Recurring schedule state, one row per schedule name |

Conventions in every script:

- Everything lives in one schema, `sinew` by default. The name must be a plain identifier (letter or underscore, then letters, digits and underscores, at most 63 characters). It is validated before it is placed in SQL.
- `tenant` is `NOT NULL` with an empty string for services without tenancy, so it can lead a key. It leads the keys of `outbox`, `inbox`, `saga` and `receipt`. `quarantine` is keyed by its own ID, and `lease` and `recurring` have no tenant.
- Message IDs are text, not `uuid`: an ID is an opaque string on the wire.
- Times are `timestamptz` on PostgreSQL and `datetimeoffset` on SQL Server. The stores pass times as parameters from the `TimeProvider` you supply.
- On SQL Server, key columns use the binary collation `Latin1_General_100_BIN2`, so `Order-1` and `order-1` are different keys, as on PostgreSQL.

## Commit-order sequence

`outbox.sequence` orders rows within a shard and is assigned at commit, so sequence order is commit order ([ADR M2](/adr/M2-outbox-ordering), [ADR M4](/adr/M4-efcore-store)). On PostgreSQL a deferred constraint trigger, `outbox_assign_sequence`, draws the numbers under a transaction-scoped advisory lock. On SQL Server there is no deferred trigger, so the client runs a step just before COMMIT that takes an application lock in exclusive mode (`sp_getapplock`) and reserves a range from a sequence object (`sp_sequence_get_range`). A relay claim takes the same lock in shared mode, so it cannot start between one transaction's sequence step and that transaction's commit. A committed row always has a sequence. If a claim finds a row without one (a disabled trigger on PostgreSQL, a transaction that did not commit through the store on SQL Server), it throws instead of sending the row.

## Outbox indexes

| Index | Definition | Used by |
|---|---|---|
| `outbox_message_unique` | Unique `(tenant, message_id)`; the primary key on SQL Server | Staging, cancel |
| `outbox_sequence_unique` | Unique `(sequence)` (SQL Server: filtered to non-NULL, because a unique constraint treats NULLs as one value) | Marking and releasing claimed rows by sequence |
| `outbox_ready` | `(shard, sequence) WHERE status = 0` | The relay claim, and so the claim's order |
| `outbox_message_id` | `(message_id)` | Lookups by message ID |
| `outbox_sent` | Sent rows only, by `COALESCE(sent_at, due_at)` on PostgreSQL and by `sent_at` on SQL Server | Retention |

The SQL Server claim names `outbox_ready` in a table hint, `WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(outbox_ready))`. Without the hint the optimizer may scan the clustered index and sort. A claim on that plan keeps update locks on rows it read but did not take, and `READPAST` then makes a claim on the seek plan skip them, so two concurrent claims can both come back empty while rows wait. The PostgreSQL claim uses `FOR UPDATE SKIP LOCKED` and needs no hint. `outbox_ready` and `outbox_sequence_unique` are in all three scripts.

The relay marks and releases rows by `sequence`, not by message ID, because a message ID is unique only within its tenant. The store contract keeps overloads that take message IDs for stores written before the sequence overloads; see [relay](/design/relay#signal-mode-shard-cycle).

## The two PostgreSQL schemas differ

They share the default schema name, the function and trigger name `outbox_assign_sequence` and the `messaging` version row, but they are not copies:

- The saga `id` is `uuid` in the PostgreSQL store and `text` in the EF Core store. `recent_message_ids` is `text[]` against JSON text.
- The trigger body differs. The PostgreSQL store updates the one inserted row. The EF Core store numbers every row still without a sequence in staging order (`stage_ordinal`), because EF Core inserts a batch in key order.

Because the trigger function would be overwritten by whichever store ran last, a schema belongs to one store. Each store stamps an owner row in `schema_version` (`store.npgsql` or `store.efcore`) and refuses to start on a schema that holds the other's. The refused start is not committed, so the other store's function is left as it was. Use a different schema name for each store.

## Versions and upgrades

`schema_version` holds a `messaging` row with the layout version. `EnsureAsync` stamps it when absent and refuses a database whose version is newer than the package knows. The PostgreSQL store also refuses a version below 3: versions 1 and 2 were development layouts that no release used, and there is no upgrade for them.

Changes within a version are additive and guarded. A column added after the first layout of a version is added by an `ALTER` guarded by a catalog check (`information_schema.columns` on PostgreSQL, `COL_LENGTH` on SQL Server), because `ALTER TABLE` takes an exclusive lock even when the column exists and the script runs on every start. A table added later is created with a guard as well: `receipt` and `recurring` of the EF Core stores are not in a schema that 1.0.0 created, and appear the next time the script runs. The guarded columns today are `outbox.sent_at`, `quarantine.resolved_by` and `quarantine.resolution_note`, in all three scripts. On SQL Server an index that names a new column is created through `EXEC`, because a batch that names a column the table does not have yet fails to compile before the `ALTER` above it runs.

After the first release, a schema change within a major version must be additive and guarded. A change that cannot be additive needs a numbered script and a version bump. No migration runner exists, and none is planned until such a change is needed.

## How the scripts are built and checked

Each script is a `.sql` file embedded in the assembly that runs it, under an explicit resource name, and rendered with three tokens: the raw schema name for string literals, the quoted schema name for identifiers and, in T-SQL only, the binary collation clause. The loader is internal; `PostgreSqlSchema.Script` and `EfCoreSchema.Script` stay the public entry points. DML stays in C# next to the code that binds its parameters.

The scripts in `scripts/sql` are the output for the default schema name. Tests render each script through the loader the stores use and fail when the result differs from the committed file, when a token is left in the output, or when the resource is missing from the assembly under its explicit name. After an intended change, run the test once with `SINEW_UPDATE_SQL=1` to rewrite the files, then review the diff. The files are pinned to LF line endings by `.gitattributes`, and the release workflow attaches them to the GitHub release.

A script for another schema name is rendered, not committed: call `Script(schema)`.

## Not built

- Partitioning, row-level security for shared tenancy, and CDC relay mode.
- A migration runner and numbered upgrade scripts.
- A tenant catalog table. Tenancy is a column on every key.
- Stores for DynamoDB and MongoDB.

## Related

- [ADR M15: Where the SQL lives](/adr/M15-sql-assets)
- [PostgreSQL message store](/guide/stores/postgresql-message-store)
- [Entity Framework Core store](/guide/stores/entity-framework-core)
- [Versioning and compatibility](/design/versioning-and-compatibility)
