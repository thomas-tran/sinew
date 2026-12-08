---
title: PostgreSQL store overview
description: What the PostgreSQL message store provides today, and the PostgreSQL features that are not built.
type: concept
area: durability
verified: af13b92
---

# PostgreSQL store overview

::: info Status
Built and tested on net10.0 and net11.0. Verified against: PostgreSQL 17.6 in Docker. Not verified: other PostgreSQL versions, standbys, managed offerings, production scale. Decision records: [ADR M2](/adr/M2-outbox-ordering), [ADR M15](/adr/M15-sql-assets).
:::

PostgreSQL is a core message store. The details of the package are on [PostgreSQL message store](/guide/stores/postgresql-message-store); this page says where it fits and what is not built.

## Definition

The PostgreSQL store keeps the outbox, inbox, saga state, quarantine, leases, idempotency receipts and recurring schedules in your service's own PostgreSQL schema, and commits them in your database transaction. A [message store](/guide/stores/message-store) is the contract it implements.

## Context

Use `Sinew.Store.PostgreSql` when you write SQL yourself (Npgsql, Dapper). Use the [EF Core store](/guide/stores/entity-framework-core) when the service uses EF Core. A schema belongs to one of the two; give each its own schema name.

## How it works

Staging writes an outbox row in your transaction. A deferred trigger numbers the rows at commit so sequence order is commit order. The polling relay claims due rows per shard with `FOR UPDATE SKIP LOCKED` under a lease and a fencing token. See the [outbox and relay](/guide/messaging/outbox-and-relay) page and the [schema design](/design/message-store-schema).

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `PostgreSqlStoreOptions.Schema` | `sinew` | A plain identifier, at most 63 characters | Schema that holds the tables |

## Limits and non-goals

Not built: CDC relay mode, signal wake-up, row-level security for shared tenancy, partitioned tables, a migration runner, per-tenant data sources, and guidance for managed offerings (not verified on any). The relay polls.

## Related

- [PostgreSQL message store](/guide/stores/postgresql-message-store)
- [Message store schema](/design/message-store-schema)
- [Choosing a store](/guide/stores/)
