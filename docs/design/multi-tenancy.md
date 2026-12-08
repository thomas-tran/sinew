---
title: Multi-tenancy design
description: What the tenant key design is today and which isolation models are not built.
type: design
area: durability
verified: af13b92
---

# Multi-tenancy design

::: info Status
Built: the tenant as a key column and envelope header. Not built: everything else on this page under Not built. Verified against the stores and the conformance kit; no decision record exists for the not built parts.
:::

## Context

Services need to serve many tenants. The first release scopes framework records by key and defers isolation models that need infrastructure.

## Constraints

- Message IDs are opaque strings and must be unique within a tenant ([ADR M8](/adr/M8-string-identity-and-wire-profiles)).
- `tenant` leads every key, never NULL, so it can be a prefix for partitioning later.
- The relay and the stores read time and shard from the same inputs for every tenant.

## Decision

Isolation is by key inside one database. A service without tenancy uses the empty string.

## Invariants

- Two tenants never share an inbox record, saga instance, receipt or cancel target.
- A shard is a function of tenant and ordering key only.

## What is built

The tenant is a text value carried with the message and used as the first part of every key the framework stores. Isolation is by key within one database. Nothing else.

| Where | What exists |
|---|---|
| Caller context | A caller can carry a tenant |
| Envelope | A tenant header travels with the message (`StageOptions` sets it per message) |
| Outbox, inbox, saga, quarantine | `tenant` is `NOT NULL`, an empty string for a service without tenancy, and leads the key. Message IDs are unique within a tenant, inbox keys are `(tenant, consumer, message_id)`, saga keys `(tenant, saga_type, correlation_id)` |
| Shards | A shard is chosen by a stable hash of tenant and ordering key |
| Idempotency receipts | A receipt belongs to one route, one caller and one tenant |
| Quarantine | `QuarantineQuery.Tenant` filters a listing. It is a filter, not an access check |
| Encryption | The key provider is asked for a key per contract and tenant, and the tenant is bound into the encryption associated data |

## Not built

A tenant catalog, a per-tenant store or data source, row-level security, schema-per-tenant or database-per-tenant isolation, fair scheduling of relays and consumers across tenants, per-tenant limits, and moving a tenant between models. A deployment that needs hard isolation today must run a separate service and database per tenant.

## Consequences

Hard isolation needs a separate database. Moving to a catalog or per-tenant stores later is additive because the key already carries the tenant.

## Related

- [Multi-tenancy guide](/guide/multi-tenancy)
- [Message store schema](/design/message-store-schema)
