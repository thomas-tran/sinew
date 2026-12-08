---
title: Scale tiers
description: Sinew has no scale tier setting; this page says how the built parts scale.
type: concept
area: operations
verified: af13b92
---

# Scale tiers

::: info Status
Not built. There is no `ScaleTier`, no tier defaults and no throughput target that was measured. Nothing on this page is a feature. Built today: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [in-memory](/guide/transports/in-memory), the PostgreSQL and EF Core stores, and the Key Vault key provider.
:::

## Definition

A scale tier was designed as a named set of defaults for the durable path. The code has no such setting. You set each option yourself.

## Context

The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- Outbox shards and relay instances: [Outbox and relay](/guide/messaging/outbox-and-relay).
- Consumer concurrency: `MaxInFlight` on a subscription, per-key order in [Ordered processing](/guide/messaging/ordered-processing), batching in [Batch processing](/guide/messaging/batch-processing).
- No throughput figure is published. Benchmarks live in the repository `benchmarks` folder; this site records none for the durable path.

## Related

- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Admission and deadlines](/guide/hyperscale/admission)
- [Observability](/guide/observability)
