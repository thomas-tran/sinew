---
title: Stores
description: What a message store is, why it must be your own business database, and how the in-memory, PostgreSQL and EF Core stores commit outbox, inbox and saga state with your data.
type: concept
area: durability
verified: 5457b84
---

# Stores

::: info Status
Built. Tested on .NET 10 and .NET 11: the in-memory store, the PostgreSQL store (Npgsql), the EF Core store on SQL Server and PostgreSQL, and the Cosmos DB store, each through the store conformance kit. Verified against: PostgreSQL 17.6 in Docker and SQL Server on LocalDB (the SQL Server 2022 Linux container in CI), and the Cosmos DB emulator. Not verified: Azure SQL, availability groups and standbys, a SQL Server edition other than LocalDB and the 2022 container, production-sized tables. Not built: DynamoDB, MongoDB, SQLite and MySQL stores, a SQL Server store without EF Core, enlisting a second `DbContext`, per-tenant stores. Decision records: [ADR M2](/adr/M2-outbox-ordering), [ADR M4](/adr/M4-efcore-store), [ADR M15](/adr/M15-sql-assets), [ADR M21](/adr/M21-cosmos-db-store).
:::

A message store is the part of your own database that holds what must commit together with your business data. You pick one per service.

## Definition

A **message store** implements `IMessageStore` and `IStoreTransaction` from `Sinew.Messaging`. It holds the outbox, the inbox, saga state, quarantine, relay leases, idempotency receipts and recurring schedules. See the [glossary](/reference/glossary).

## Context

Atomicity needs one database. If the store is a different database from your business data, the [outbox](/concepts/outbox) is not atomic with your writes. The store sits under the outbox, the consumer's [inbox](/concepts/inbox-and-idempotency), [sagas](/concepts/sagas) and quarantine, and it supplies the leases the [relay](/concepts/relay) uses.

## Concepts

### One transaction for everything

Everything the framework writes goes through one `IStoreTransaction`. Disposing it without `CommitAsync` rolls back every write made through it. A message, its inbox record and the saga state it changed commit together or not at all.

### Joining your transaction

A store can start its own transaction or join yours. The PostgreSQL store joins an Npgsql connection and transaction you already hold. The EF Core store joins your `DbContext`: staged rows are written by the next `SaveChanges`, with your entities. A joined transaction never commits or rolls back on its own.

### Optional capabilities

Beyond the core contract a store may implement optional interfaces that the library tests for: `IScopedStoreTransaction`, `IReceiptTransaction`, `IRecurringTransaction`, `IQuarantineTransaction`, `IOutboxQuarantineStore`, `IRetentionStore`, `IOutboxBacklogStore` and `IStoreClock`. A new capability is added as a new interface so a store compiled against 1.0 keeps working ([ADR P1](/adr/P1-public-api-shape-rules-for-1-0)).

### Schema ownership

The PostgreSQL store and the EF Core store both default to the schema `sinew` and are not interchangeable. Each stamps an owner row and refuses a schema the other has used. The schema has an integer version, and a build refuses a database whose version is newer than it supports.

## How it works

1. You register a store on the messaging builder and create the schema once, at start or in a migration. Registration does not create tables.
2. A staging call writes an outbox row through the transaction. Atomic with your writes.
3. At commit the store assigns the outbox sequence so rows are claimed in commit order. PostgreSQL uses a deferred trigger and an advisory lock; SQL Server uses an application lock and a sequence range in a step run just before COMMIT.
4. The relay claims rows with a fencing token and marks them with it, so a stale relay cannot overwrite a newer one.
5. The inbox insert-if-absent keeps `(tenant, consumer, message ID)` unique; a concurrent duplicate waits for the first transaction.

No existing diagram shows a store's internals. The tables are the structure:

| Table | Purpose |
|---|---|
| `outbox` | One row per staged message with shard, envelope, payload, due time, claim owner and fencing token |
| `inbox` | Primary key `(tenant, consumer, message_id)` with the payload hash |
| `saga` | Primary key `(tenant, saga_type, correlation_id)` with version, status and state |
| `lease` | One row per resource with owner, fencing token and expiry |
| `schema_version` | Applied version and the owner stamp |

## Using it

Open the PostgreSQL store and create the schema:

<<< @/../tests/Sinew.Store.PostgreSql.Tests/PostgreSqlSamples.cs#open-store{csharp}

Commit staged messages with the business data you already write by joining your transaction:

<<< @/../tests/Sinew.Store.PostgreSql.Tests/PostgreSqlSamples.cs#join-transaction{csharp}

With EF Core on SQL Server or PostgreSQL, add the model and register the store:

<<< @/../tests/Sinew.Store.EntityFrameworkCore.Tests/EfCoreSamples.cs#options{csharp}

## Configuration

| Option | Default | Effect |
|---|---|---|
| `UseInMemoryStore()` | n/a | Tests only; same transaction rules, nothing persisted |
| `UsePostgreSql(dataSource)` | schema `sinew` | Registers the Npgsql store; `store => store.Schema` changes the schema |
| `UseEntityFrameworkCore<TContext>()` | schema `sinew` | Registers the EF Core store |
| `RetentionOptions` (`UseRetention`) | off except expired receipts | Deletes sent outbox rows, inbox rows and resolved quarantine by age |

See the [configuration reference](/reference/configuration).

| Capability | In-memory | PostgreSQL | EF Core | Cosmos DB |
|---|---|---|---|---|
| Outbox, inbox, sagas, leases | Yes | Yes | Yes | Yes |
| Quarantine, also of outbox rows | Yes | Yes | Yes | Yes |
| Retention and backlog | Yes | Yes | Yes | Yes |
| Idempotency receipts | Yes | Yes | Yes | Yes |
| Recurring schedules | Yes | Yes | Yes | Yes |
| Native AOT | Yes | Yes | No (EF Core) | Not claimed |

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Transaction rolls back | Every write through it is undone | No outbox row, inbox record or saga change | Nothing staged | Nothing |
| Two transactions insert one inbox key | The second waits, then sees a duplicate | One effect | `sinew.duplicates` | Nothing |
| Saga version conflict | `SagaConflictException`; the runtime reloads and re-runs | One transition per version | `sinew.saga.conflicts` | Nothing |
| Schema newer than the package | Start fails with the versions named | No writes | An exception at `EnsureAsync` | Upgrade the package |
| Schema owned by the other store | Refuses | No writes | An exception naming the owner | Use one store per schema |
| Store unavailable | Staging and consuming fail; the relay backs off | Nothing lost | `MessageStoreHealthCheck` unhealthy | Restore the database |

## Security considerations

The store holds payloads and, for quarantine, raw payloads. Database access control protects them; the payload of an encrypted contract is ciphertext. Tenant leads every key, but key scoping prevents collisions, not access: code that holds a store transaction can read every tenant's rows. Use a role with only the rights the store needs (not tested with a restricted role).

## Limits and non-goals

One store per service, in the business database. Polling relay only. PostgreSQL staging transactions commit one at a time (the sequence lock); EF Core on SQL Server holds an application lock in a step before COMMIT. EF Core has no Native AOT support. A second `DbContext` cannot be enlisted. Not verified: Azure SQL, standbys, throughput on either provider, PostgreSQL other than 17.6.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Health check | `MessageStoreHealthCheck` | Unhealthy when the store does not accept a transaction |
| Gauge | `sinew.outbox.backlog`, `sinew.outbox.oldest_age` | Rows due and age of the oldest |
| Counter | `sinew.retention.deleted`, `sinew.retention.failures` | Rows deleted and failed runs, by `sinew.kind` |

Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| If your service | Use |
|---|---|
| Uses EF Core on SQL Server or PostgreSQL | The EF Core store |
| Uses Npgsql or Dapper on PostgreSQL | The PostgreSQL store |
| Uses SQL Server without EF Core | Not supported |
| Is a test | The in-memory store |
| Uses Azure Cosmos DB | [Cosmos DB store](/guide/stores/cosmos-db), after you read its limits |
| Uses DynamoDB or another database | Not built |

## Related

- [Choosing a store](/guide/stores/), [store contract](/guide/stores/message-store), [PostgreSQL store](/guide/stores/postgresql-message-store), [EF Core store](/guide/stores/entity-framework-core)
- [Message store schema design](/design/message-store-schema)
- [ADR M4](/adr/M4-efcore-store), [ADR M15](/adr/M15-sql-assets), [ADR P1](/adr/P1-public-api-shape-rules-for-1-0)

## Next steps

Read [multi-tenancy](/concepts/multi-tenancy).
