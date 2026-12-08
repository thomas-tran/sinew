---
title: Multi-tenancy
description: "What tenant support exists today: the tenant is carried with each message and is part of every stored key."
type: concept
area: durability
verified: af13b92
---

# Multi-tenancy

::: info Status
Built and tested on net10.0 and net11.0 as a key column and a header. Verified against: the store conformance kit (tenant scoping of inbox, saga and cancel) on the in-memory, PostgreSQL and EF Core stores. Not built: tenant catalog, per-tenant stores, row-level security, fair scheduling. Not verified: isolation under adversarial callers.
:::

Multi-tenancy here means one service and one database serve several tenants, and no framework record of one tenant can collide with another's.

## Definition

A **tenant** is an opaque text value on the caller context and the envelope. The framework stores it as the first column of every key.

## Context

The stores key by tenant so two tenants can use the same message ID, consumer name or saga correlation ID. The framework does not decide who may act for a tenant: your entry adapter sets the caller, and your endpoint decides which tenant a caller may query. See [access and caller identity](/guide/security/access).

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

## Security considerations

Key scoping prevents collisions, not access. Any code that holds a store transaction or `QuarantineService` can read every tenant's rows. Filter by tenant in your own endpoints and check the caller's tenant before replaying or discarding a record.

## Limits and non-goals

See Not built above. The `Sinew:Tenancy` configuration, tenant catalog and per-tenant contexts described in earlier drafts of this page do not exist.

## Related

- [Message stores](/guide/stores/)
- [Message store schema](/design/message-store-schema)
- [Quarantine](/guide/durability/quarantine)
- [Multi-tenancy design](/design/multi-tenancy)
