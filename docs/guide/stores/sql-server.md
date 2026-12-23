---
title: SQL Server
description: "How Sinew supports SQL Server: through the EF Core message store, with a commit-order step and binary key collations."
type: guide
area: durability
verified: 5457b84
---

# SQL Server

::: info Status
Built. Tested on .NET 10 and .NET 11, as part of the EF Core store. Verified against: SQL Server on LocalDB (SQL Server 2022 engine), also with `READ_COMMITTED_SNAPSHOT` on net10.0. Not verified: Azure SQL, availability groups and standbys, SQL Server editions other than LocalDB, throughput. There is no `Sinew.Store.SqlServer` package. Decision records: [ADR M4](/adr/M4-efcore-store), [ADR M15](/adr/M15-sql-assets).
:::

Sinew supports SQL Server only through the [EF Core message store](/guide/stores/entity-framework-core). This page covers what is specific to SQL Server. A dedicated ADO.NET SQL Server store is not built; see [stores that are not built](/guide/stores/other-stores).

## Prerequisites

- `Sinew.Store.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.SqlServer` and a `DbContext` on SQL Server.
- `UseSinewMessaging()` on the context options. It is required on SQL Server: without it `Join` throws before any row is staged.

## Steps

1. Map the tables with `modelBuilder.AddSinewMessaging(schema)` and register the store with `UseEntityFrameworkCore<TContext>()`, as shown on the [EF Core store](/guide/stores/entity-framework-core) page.
2. Create the tables with `EfCoreSchema.EnsureAsync` at start, or put `EfCoreSchema.Script` in a migration. The script for the default schema is `scripts/sql/efcore-sqlserver.sql` in the repository. [Create the database and tables](/guide/stores/first-start) has the complete recipe.
3. Publish through `store.Join(db)` and `StoreTransactionAccessor.Use`, then call `SaveChangesAsync`. The outbox row commits with your business rows.

The complete example is on the EF Core page and in `samples/EfCoreShop`, which runs on both providers.

## What is specific to SQL Server

| Topic | Behaviour |
|---|---|
| Commit order | There is no deferred trigger. A `DbTransactionInterceptor` runs a step just before COMMIT that takes an exclusive application lock (`sp_getapplock`) and draws a range from the `outbox_sequence` object (`sp_sequence_get_range`). Sequence order is commit order. |
| Claims | The claim statement locks rows with `UPDLOCK, READPAST, ROWLOCK` and hints `INDEX(outbox_ready)`, so every claim reads through the same index; without the hint the optimizer can pick a scan, and concurrent claims can then all come back empty while rows wait. It takes the same application lock in shared mode for the length of its statement. The lock times out after 30 seconds and the call then fails with a message that names it. |
| What bypasses ordering | A commit that does not pass through a context with `UseSinewMessaging()` (a raw `DbTransaction`, `TransactionScope`, a script) leaves rows without a sequence. The claim throws on them. These paths were not tested. |
| Key collation | Key columns use `Latin1_General_100_BIN2`, so `Order-1` and `order-1` are different keys, as on PostgreSQL. |
| Message ID type | `nvarchar(128)`, not `uniqueidentifier`. IDs are opaque strings. |
| Clustered keys | Inbox, saga and receipt primary keys are non-clustered because a key can exceed the 900-byte clustered limit. |
| Permissions | The application login needs `SELECT`, `INSERT`, `UPDATE`, `DELETE` on the tables and `UPDATE` on `outbox_sequence`. |

## Expected result

After `SaveChangesAsync`, the business rows and the outbox row exist together, and the outbox row has a `sequence`. If the save fails, neither exists.

## Troubleshooting

- `Join` throws about `UseSinewMessaging()`: add it to the context options.
- The claim throws on a row with no `sequence`: a commit bypassed the interceptor; commit through the context.
- A stager or claim fails naming the application lock after 30 seconds: another transaction held the lock; check for a long commit.

## Limits and non-goals

- Staging transactions commit one at a time. The cost has not been measured on SQL Server.
- Not trim-safe and not Native AOT compatible, because EF Core is not.
- Azure SQL and availability groups are not verified. The CI workflow runs the SQL Server tests on Ubuntu in the SQL Server container (`SINEW_ACCEPT_MSSQL_EULA=Y`); the runs recorded here are on LocalDB. See the EF Core page for the test variables.

## Next steps

- [EF Core message store](/guide/stores/entity-framework-core)
- [Message store schema](/design/message-store-schema)
