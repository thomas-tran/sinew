---
title: Multi-tenancy
description: How Sinew carries a tenant on the caller and the envelope and uses it as the first part of every stored key, and what it does not do to isolate tenants.
type: concept
area: security
verified: 0e051d9
---

# Multi-tenancy

::: info Status
Built as a key column and a header. Tested on .NET 10 and .NET 11. Verified against: the store conformance kit (tenant scoping of inbox, saga and cancel) on the in-memory, PostgreSQL and EF Core stores. Not verified: isolation under adversarial callers. Not built: a tenant catalog, per-tenant stores or data sources, row-level security, fair scheduling of relays and consumers across tenants, per-tenant limits, the `Sinew:Tenancy` configuration, moving a tenant between isolation models.
:::

Multi-tenancy here means one service and one database serve several tenants, and no framework record of one tenant can collide with another's. You need it when the same message ID, consumer name or saga correlation ID can occur for two customers.

## Definition

A **tenant** is an opaque text value on the caller context and on the envelope. The framework stores it as the first column of every key it writes. See the [glossary](/reference/glossary).

## Context

The stores key by tenant so two tenants can use the same message ID, consumer name or saga correlation. The framework does not decide who may act for a tenant: your entry adapter sets the caller and your endpoint decides which tenant a caller may query. Without the tenant in the key, a message ID reused by two customers would be treated as a duplicate and one customer's message would be dropped.

## Concepts

### The tenant travels with the message

A caller can carry a tenant. `StageOptions` sets it per message, and a message staged inside a handler inherits the tenant of the handled message. The envelope carries it as the `tenant` attribute. A service without tenancy uses an empty string.

### The tenant leads every key

| Where | Key |
|---|---|
| Outbox | Message IDs are unique within a tenant |
| Inbox | `(tenant, consumer, message_id)` |
| Saga | `(tenant, saga_type, correlation_id)` |
| Idempotency receipt | One route, one caller, one tenant |
| Shard | A stable hash of tenant and ordering key |
| Ordered lane | Tenant plus ordering key |
| Batch | One tenant per batch |

### Isolation is by key, in one database

Nothing separates tenants other than the key. A store transaction can read every tenant's rows.

## How it works

1. The entry adapter sets the caller with its tenant. The framework does not resolve or verify it.
2. When a message is staged, the tenant is copied from the caller (or `StageOptions`) into the envelope and the outbox key.
3. A consumer reads the tenant from the envelope, runs the handler as a workload caller of that tenant and records the inbox row under it.
4. The key provider is asked for a key per contract and tenant, and the tenant is bound into the encryption associated data, so a ciphertext cannot be moved to another tenant.

No diagram applies: the tenant is a field, not a flow. The key table above is the structure.

## Using it

You do not call a tenant API. Your entry adapter sets the caller with its tenant from a verified source such as a claim, and the tenant then flows into every message staged in that scope. In tests, `TestCaller.Tenant(tenant)` makes a caller of a tenant. See the [access guide](/guide/security/access) and the [multi-tenancy guide](/guide/multi-tenancy).

## Configuration

There is no tenancy configuration section. The tenant comes from the caller and from `StageOptions`, and from the envelope on the consumer side.

| Setting | Default | Effect |
|---|---|---|
| `CallerContext.Tenant` | none | Tenant of the caller |
| `StageOptions` tenant | the caller's tenant | Tenant of one staged message |
| `QuarantineQuery.Tenant` | none | Narrows a quarantine listing; a filter, not an access check |

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Two tenants send the same message ID | Treats them as different messages | No false duplicate | Both handled | Nothing |
| A caller supplies another tenant's value | Uses it; the framework does not verify it | None | Rows under that tenant | Set the tenant only from a verified source in the entry adapter |
| Code lists quarantine without a tenant filter | Returns every tenant's records | None | All rows | Filter by tenant and check the caller before replay or discard |

## Security considerations

Key scoping prevents collisions, not access. Any code that holds a store transaction or `QuarantineService` can read every tenant's rows. Filter by tenant in your own endpoints and check the caller's tenant before replaying or discarding a record. The tenant is plaintext in the envelope even when the payload is encrypted. A deployment that needs hard isolation today runs a separate service and database per tenant.

## Limits and non-goals

Not built: a tenant catalog, a per-tenant store or data source, row-level security, schema-per-tenant or database-per-tenant isolation, fair scheduling across tenants, per-tenant limits and rate limits, and the move of a tenant between models. A noisy tenant can use the whole relay and consumer capacity. Not verified: isolation under adversarial callers.

## Operations

No metric is tagged by tenant. Watch `sinew.outbox.oldest_age` and `sinew.relay.cycle.age` for a backlog that one tenant may cause, and use the tenant filter of the quarantine listing to find a tenant's rejected messages. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| Shared service, shared database, collision-free keys | The built key scoping |
| Hard isolation between customers | One service and one database per tenant |
| Per-tenant fairness or limits | Not built |

## Related

- [Multi-tenancy guide](/guide/multi-tenancy), [quarantine](/guide/durability/quarantine)
- [Multi-tenancy design](/design/multi-tenancy), [message store schema](/design/message-store-schema)

## Next steps

Read the [security model](/concepts/security-model).
