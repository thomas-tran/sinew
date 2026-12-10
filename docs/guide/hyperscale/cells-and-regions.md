---
title: Cells and regions
description: Sinew has no cell routing or multi-region support; this page says what exists.
type: concept
area: operations
verified: 5457b84
---

# Cells and regions

::: info Status
Not built. There is no `ICellRouter`, `ICellMap`, `Cells` configuration or cell and region envelope extension. Nothing on this page is a feature. Built today: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [in-memory](/guide/transports/in-memory), the PostgreSQL and EF Core stores, and the Key Vault key provider.
:::

## Definition

A cell is a full copy of a service stack that serves a slice of customers. Sinew does not model cells. Each service owns its own store and transport; running several stacks, and routing customers to them, is yours to build.

## Context

The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- Run separate deployments with their own store and transport, and route at the edge.
- Message IDs are opaque strings kept on resend, so the inbox of a consumer recognises a resent message. Replication between regions was not verified.

## Related

- [Scale tiers](/guide/hyperscale/scale-tiers)
- [Multi-tenancy](/guide/multi-tenancy)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
