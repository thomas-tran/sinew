---
title: Local queues
description: Local (in-process, durable) queues are not built; what to use instead for background work inside one service.
type: design
area: messaging
verified: 5457b84
---

# Local queues

::: info Status
Not built. There is no `[LocalQueue]` attribute, no local queue API and no durable-local transport in the code. The roadmap lists durable local queues as item 1.1 ([roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md)). Verified against: a search of `src/` for the names.
:::

Local queues are not built. A local queue would run an event handler in the background inside the same service, with its own parallelism limit, and survive a restart. Local `IEvent` handlers run inline, in the caller's scope; see [handlers](/guide/handlers/events).

## What to use instead

| You want | Use today |
|---|---|
| The caller does not wait, and the work must survive a restart | Publish an `IIntegrationEvent` and subscribe to it in the same service. The event goes through the outbox, the relay and the transport. See [publishing integration events](/guide/messaging/publishing-integration-events). |
| A limit on parallel work | `SubscriptionOptions.MaxInFlight` (default 1) on the subscription. See [consumer host](/guide/messaging/consumer-host). |
| Work later | [Scheduling](/guide/messaging/scheduling). |
| Work in the same process, no durability | Your own `BackgroundService`. Sinew gives no help here. |

The in-memory transport works inside one process, but it is meant for tests and local development.

## Related

- [Messaging overview](/guide/messaging/)
- [Consumer host](/guide/messaging/consumer-host)
