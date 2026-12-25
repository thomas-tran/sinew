---
title: Message stores
description: What a message store holds, which stores exist in version 1 and how to choose between them.
type: concept
area: durability
verified: 5457b84
---

# Message stores

::: info Status
Built. Tested on .NET 10 and .NET 11: the in-memory store, the PostgreSQL store (Npgsql), the EF Core store on SQL Server and PostgreSQL, and the Cosmos DB store. Verified against: PostgreSQL 17.6 in Docker, SQL Server on LocalDB, the Cosmos DB emulator. Not verified: Azure SQL, standbys, production scale. Not built: DynamoDB, MongoDB, SQLite, MySQL, Spanner, a dedicated SQL Server package. Decision records: [ADR M4](/adr/M4-efcore-store), [ADR M15](/adr/M15-sql-assets), [ADR M21](/adr/M21-cosmos-db-store).
:::

A message store is the part of your service's own database that holds what must commit with your business data: the outbox, the inbox, saga state, quarantine, relay leases, idempotency receipts and recurring schedules. You pick one store per service.

## Definition

A **message store** implements `IMessageStore` and `IStoreTransaction` from `Sinew.Messaging`. Everything the framework writes goes through one store transaction, so a message, its inbox record and the saga state it changed commit together or not at all. See the [store contract](/guide/stores/message-store).

## Context

Without a store in the same database as your business data, a message cannot commit atomically with the change that caused it. A store sits under the outbox, the consumer inbox, sagas and quarantine. See [durable messaging](/guide/durability/).

## Concepts

### The store must be your business database

Choose the database the service already owns. If the store is a different database, the outbox is not atomic with your business writes.

### One schema, one store

The PostgreSQL store and the EF Core store both default to the schema `sinew` and are not interchangeable. Each stamps an owner row and refuses a schema the other has used.

## How it works

Registration is one call on the messaging builder. The store does not create tables for you at registration; you run the schema script from a deployment step or at start. [Create the database and tables](/guide/stores/first-start) has a recipe for each store.

| Store | Package | Registration | Tables created by |
|---|---|---|---|
| In-memory | `Sinew.Messaging` | `UseInMemoryStore()` | Nothing; tests only |
| PostgreSQL | `Sinew.Store.PostgreSql` | `UsePostgreSql(dataSource)` | `PostgreSqlSchema.EnsureAsync` or `Script` |
| EF Core, SQL Server or PostgreSQL | `Sinew.Store.EntityFrameworkCore` | `UseEntityFrameworkCore<TContext>()` | `EfCoreSchema.EnsureAsync` or `Script` |

## Using it

See [PostgreSQL message store](/guide/stores/postgresql-message-store) and [EF Core message store](/guide/stores/entity-framework-core) for complete examples that are compiled in the repository.

## Compare and choose

| If your service... | Use | Because |
|---|---|---|
| Uses EF Core on SQL Server or PostgreSQL | [EF Core store](/guide/stores/entity-framework-core) | `SaveChangesAsync` writes the outbox row with your entities |
| Uses Npgsql or Dapper on PostgreSQL | [PostgreSQL store](/guide/stores/postgresql-message-store) | You join your own connection and transaction |
| Uses SQL Server without EF Core | Not supported | There is no ADO.NET SQL Server store; see [SQL Server](/guide/stores/sql-server) |
| Is a test | In-memory store | Same transaction rules, nothing persisted |
| Keeps its data in Azure Cosmos DB | [Cosmos DB store](/guide/stores/cosmos-db) | Your documents commit with the outbox, if they share its logical partition |
| Uses DynamoDB or another database | Not supported | See [stores that are not built](/guide/stores/other-stores) |

What each store supports today:

| Capability | In-memory | PostgreSQL | EF Core | Cosmos DB |
|---|---|---|---|---|
| Outbox, inbox, sagas, leases | Yes | Yes | Yes | Yes |
| Quarantine (`IQuarantineTransaction`) | Yes | Yes | Yes | Yes |
| Quarantine of outbox rows (`IOutboxQuarantineStore`) | Yes | Yes | Yes | Yes |
| Retention (`IRetentionStore`, `IOutboxBacklogStore`) | Yes | Yes | Yes | Yes |
| Idempotency receipts (`IReceiptTransaction`) | Yes | Yes | Yes | Yes |
| Recurring schedules (`IRecurringTransaction`) | Yes | Yes | Yes | Yes |
| Relay mode | Polling | Polling | Polling | Polling |
| Native AOT | Yes | Yes | No (EF Core) | Not claimed |

## Configuration

The store options are `PostgreSqlStoreOptions.Schema` (default `sinew`) for PostgreSQL and the `schema` argument of `ModelBuilder.AddSinewMessaging` for EF Core. The Cosmos DB store has [its own](/guide/stores/cosmos-db#configuration). There is no `Sinew:Store:*` configuration section. Retention and relay options are on their own pages.

## Behaviour under failure

| Failure | What the framework does | What you do |
|---|---|---|
| Store unavailable during a publish | The publish throws; nothing is staged | Retry the request |
| Store unavailable in the relay | The cycle fails and is retried after backoff; see [failure behaviour](/guide/operations/failure-behaviour) | Restore the database |
| The tables do not exist | The host starts, the relay cycle fails and `OutboxRelayHealthCheck` is unhealthy | [Create them](/guide/stores/first-start); the relay recovers without a restart |
| Schema version newer than the package | `EnsureAsync` refuses | Upgrade the package |
| Schema owned by the other store | `EnsureAsync` refuses before committing | Use a different schema name |

## Security considerations

The store holds message payloads. Protect the database as you protect business data. Payloads of contracts registered with encryption are stored as ciphertext (see [encryption](/guide/security/encryption)). The framework reads time from the `TimeProvider` you give it, never from the database clock.

## Limits and non-goals

Polling relay only. No CDC, no row-level security, no partitioned tables, no migration runner. See [stores that are not built](/guide/stores/other-stores).

## Operations

Relay and backlog metrics are on [messaging telemetry](/guide/messaging/telemetry). The outbox runbook is [blocked outbox shard](/guide/operations/outbox-runbook).

## Related

- [Store contract and in-memory store](/guide/stores/message-store)
- [Message store schema](/design/message-store-schema)
- [Retention](/guide/messaging/retention)
- [Multi-tenancy](/guide/multi-tenancy)
