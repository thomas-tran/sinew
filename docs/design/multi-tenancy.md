---
title: Multi-tenancy design
description: What the tenant key design is today and which isolation models are not built.
type: design
area: durability
verified: 5457b84
---

# Multi-tenancy design

::: info Status
Built: the tenant as a key column and envelope header, in the in-memory, PostgreSQL and EF Core stores. Tested on .NET 10 and .NET 11. Verified against: unit tests of the stores and the relay (including two tenants with one message ID) and PostgreSQL 17.6. The store conformance kit has no tenant isolation case (CK-S13). Not built: everything under [Not built](#not-built). No decision record exists for the not built parts.
:::

## Context

Services need to serve many tenants. The first release scopes framework records by key and defers isolation models that need infrastructure.

## Constraints

- Message IDs are opaque strings and must be unique within a tenant ([ADR M8](/adr/M8-string-identity-and-wire-profiles)).
- `tenant` is never NULL and leads the key of the outbox, inbox, saga and receipt tables, so it can be a prefix for partitioning later.
- The relay treats every tenant alike: it claims by shard, with no per-tenant queue, share or limit.

## Decision

Isolation is by key inside one database. A service without tenancy uses the empty string.

## Invariants

- Two tenants never share an inbox record, saga instance, receipt or cancel target, and the relay marks and releases outbox rows by their unique sequence, so a message ID that two tenants both used is never settled for the wrong one.
- A shard is a function of the tenant and the ordering key only, or of the tenant and the message ID when there is no ordering key.

## What is built

The tenant is a text value carried with the message and used as the first part of the key of the tables listed below. Isolation is by key within one database. Nothing else.

| Where | What exists |
|---|---|
| Caller context | A caller can carry a tenant |
| Envelope | A tenant header travels with the message (`StageOptions` sets it per message) |
| Outbox, inbox, saga | `tenant` is `NOT NULL`, an empty string for a service without tenancy, and leads the key. Outbox rows are unique by `(tenant, message_id)`, inbox keys are `(tenant, consumer, message_id)`, saga keys `(tenant, saga_type, correlation_id)` |
| Quarantine | `tenant` is `NOT NULL`. The primary key is the quarantine ID, which is unique across the store. A unique index on `(tenant, consumer, message_id)` stops an active message being parked twice |
| Scheduled messages and cancel | A scheduled message is an outbox row. `CancelScheduledAsync` matches only the caller's tenant |
| Leases, recurring schedules | No tenant. A lease is named by its resource, and a recurring schedule by its name, per service |
| Shards | A shard is chosen by a stable hash of tenant and ordering key |
| Idempotency receipts | The key is `(tenant, scope, key)`. The scope names the route and the caller. The EF Core stores have no receipt table |
| Quarantine | `QuarantineQuery.Tenant` filters a listing. It is a filter, not an access check |
| Encryption | The key provider is asked for the current key ID per contract and tenant, and the tenant is bound into the encryption associated data |

## Not built

A tenant catalog, a per-tenant store or data source, row-level security, schema-per-tenant or database-per-tenant isolation, fair scheduling of relays and consumers across tenants, per-tenant limits, and moving a tenant between models. A deployment that needs hard isolation today must run a separate service and database per tenant.

## Consequences

Hard isolation needs a separate database. Moving to a catalog or per-tenant stores later is additive because the key already carries the tenant.

## Related

- [Multi-tenancy guide](/guide/multi-tenancy)
- [Message store schema](/design/message-store-schema)
