---
title: Message store schema
description: The tables the PostgreSQL and EF Core message stores create, how the scripts are built and checked, and the rules for changing them.
type: design
area: durability
verified: 9527a57
---

# Message store schema

The message store holds what the framework must commit with your business data: outbox rows, inbox records, saga state, quarantine, leases and, in the PostgreSQL store, idempotency receipts and recurring schedules. This page describes the tables as they ship. Choosing a store is covered in [stores](/guide/stores/), and the decision on where the SQL lives is [ADR M15](/adr/M15-sql-assets).

## What ships

Three scripts, one per store and dialect. They are separate on purpose: the two PostgreSQL schemas differ in function (see [the two PostgreSQL schemas differ](#the-two-postgresql-schemas-differ)).

| Store | Package | Dialect | Script in the repository | Version |
|---|---|---|---|---|
| PostgreSQL (Npgsql) | `Sinew.Store.PostgreSql` | PostgreSQL | `scripts/sql/postgresql-store.sql` | 3 |
| EF Core on PostgreSQL | `Sinew.Store.EntityFrameworkCore` | PostgreSQL | `scripts/sql/efcore-postgresql.sql` | 1 |
| EF Core on SQL Server | `Sinew.Store.EntityFrameworkCore` | T-SQL | `scripts/sql/efcore-sqlserver.sql` | 1 |

Cosmos DB, DynamoDB and MongoDB stores are planned and have no schema yet.

## Tables

| Table | PostgreSQL store | EF Core stores | Purpose |
|---|---|---|---|
| `schema_version` | yes | yes | One row per component: the applied version, and the owner row (see below) |
| `outbox` | yes | yes | One row per staged message. `sequence` is NULL until the staging transaction commits |
| `inbox` | yes | yes | Primary key `(tenant, consumer, message_id)`, which is the dedupe check |
| `saga` | yes | yes | Primary key `(tenant, saga_type, correlation_id)` |
| `quarantine` | yes | yes | Refused messages parked for replay, with who resolved them and when |
| `lease` | yes | yes | One row per resource, with owner, fencing token and expiry |
| `receipt` | yes | no | Idempotency receipts |
| `recurring` | yes | no | Recurring schedule state |

Conventions in every script:

- Everything lives in one schema, `sinew` by default. The name must be a plain identifier (letter or underscore, then letters, digits and underscores, at most 63 characters). It is validated before it is placed in SQL.
- `tenant` is `NOT NULL` with an empty string for services without tenancy, so it can lead every key.
- Message IDs are text, not `uuid`: an ID is an opaque string on the wire.
- Times are `timestamptz` on PostgreSQL and `datetimeoffset` on SQL Server. The stores pass times as parameters from the `TimeProvider` you supply.
- On SQL Server, key columns use the binary collation `Latin1_General_100_BIN2`, so `Order-1` and `order-1` are different keys, as on PostgreSQL.

## Commit-order sequence

`outbox.sequence` orders rows within a shard and is assigned at commit, so sequence order is commit order ([ADR M2](/adr/M2-outbox-ordering), [ADR M4](/adr/M4-efcore-store)). On PostgreSQL a deferred constraint trigger, `outbox_assign_sequence`, draws the numbers under a transaction-scoped advisory lock. On SQL Server there is no deferred trigger, so the client runs a step just before COMMIT that takes an application lock and draws a range from a sequence object. The relay claims only rows that have a sequence.

## The two PostgreSQL schemas differ

They share the default schema name, the function and trigger name `outbox_assign_sequence` and the `messaging` version row, but they are not copies:

- The saga `id` is `uuid` in the PostgreSQL store and `text` in the EF Core store. `recent_message_ids` is `text[]` against JSON text.
- The trigger body differs. The PostgreSQL store updates the one inserted row. The EF Core store numbers every row still without a sequence in staging order (`stage_ordinal`), because EF Core inserts a batch in key order.
- The EF Core store has no `receipt` or `recurring` table.

Because the trigger function would be overwritten by whichever store ran last, a schema belongs to one store. Each store stamps an owner row in `schema_version` (`store.npgsql` or `store.efcore`) and refuses to start on a schema that holds the other's. The refused start is not committed, so the other store's function is left as it was. Use a different schema name for each store.

## Versions and upgrades

`schema_version` holds a `messaging` row with the layout version. `EnsureAsync` stamps it when absent and refuses a database whose version is newer than the package knows. The PostgreSQL store also refuses a version below 3: versions 1 and 2 were development layouts that no release used, and there is no upgrade for them.

Changes within a version are additive and guarded. A column added after the first layout of a version is added by an `ALTER` guarded by a catalog check (`information_schema.columns` on PostgreSQL, `COL_LENGTH` on SQL Server), because `ALTER TABLE` takes an exclusive lock even when the column exists and the script runs on every start. The guarded columns today are `outbox.sent_at`, `quarantine.resolved_by` and `quarantine.resolution_note`, in all three scripts. On SQL Server an index that names a new column is created through `EXEC`, because a batch that names a column the table does not have yet fails to compile before the `ALTER` above it runs.

After the first release, a schema change within a major version must be additive and guarded. A change that cannot be additive needs a numbered script and a version bump. No migration runner exists, and none is planned until such a change is needed.

## How the scripts are built and checked

Each script is a `.sql` file embedded in the assembly that runs it, under an explicit resource name, and rendered with three tokens: the raw schema name for string literals, the quoted schema name for identifiers and, in T-SQL only, the binary collation clause. The loader is internal; `PostgreSqlSchema.Script` and `EfCoreSchema.Script` stay the public entry points. DML (about 40 statements) stays in C# next to the code that binds its parameters.

The scripts in `scripts/sql` are the output for the default schema name. Tests render each script through the loader the stores use and fail when the result differs from the committed file, when a token is left in the output, or when the resource is missing from the packed assembly. After an intended change, run the test once with `SINEW_UPDATE_SQL=1` to rewrite the files, then review the diff. The files are pinned to LF line endings by `.gitattributes`, and the release workflow attaches them to the GitHub release.

A script for another schema name is rendered, not committed: call `Script(schema)`.

## Not built

- Partitioning, row-level security for shared tenancy, and CDC relay mode.
- A migration runner and numbered upgrade scripts.
- A tenant catalog table. Tenancy is a column on every key.
- Stores for Cosmos DB, DynamoDB and MongoDB.

## Related

- [ADR M15: Where the SQL lives](/adr/M15-sql-assets)
- [PostgreSQL message store](/guide/stores/postgresql-message-store)
- [Entity Framework Core store](/guide/stores/entity-framework-core)
- [Versioning and compatibility](/design/versioning-and-compatibility)
