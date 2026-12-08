---
title: CDC relay
description: Sinew has no change-data-capture relay; the relay claims outbox rows through the store.
type: concept
area: operations
verified: af13b92
---

# CDC relay

::: info Status
Not built. There is no CDC relay, no `Relay:Mode` setting and no `dotnet sinew store migrate --relay cdc` command. Nothing on this page is a feature. Built today: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [in-memory](/guide/transports/in-memory), the PostgreSQL and EF Core stores, and the Key Vault key provider.
:::

## Definition

A CDC relay would read committed outbox rows from the database change log instead of claiming them. The built relay claims rows shard by shard under a lease ([Outbox and relay](/guide/messaging/outbox-and-relay)). The store conformance kit mentions CDC in a comment only.

## Context

The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- Use the built relay. Scale it with outbox shards and relay instances, as [Outbox and relay](/guide/messaging/outbox-and-relay) describes.
- Watch `sinew.outbox.oldest_age` and `sinew.relay.shards.failing` ([Observability](/guide/observability)).

## Related

- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Relay design](/design/relay)
- [Scale tiers](/guide/hyperscale/scale-tiers)
