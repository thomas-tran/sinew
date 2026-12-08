---
title: Topics and broadcast
description: What exists for topics and broadcast delivery (the SPI fields only, no transport uses them) and what is not built.
type: design
area: messaging
verified: af13b92
---

# Topics and broadcast

::: info Status
Not built as a feature. The transport contracts carry fields for topics and for a broadcast consumer mode, and the topic field is written on the wire envelope type, but no API stages a message with a topic and no transport accepts a broadcast subscription. Verified against: the source of `TransportContracts.cs` and the three transports.
:::

A topic would let a subscriber receive part of a stream, and broadcast would let every running instance of a service receive a control message. Neither works today. This page records what is in the code so you can tell it from a feature.

## What exists in the code

| Item | Where | State |
|---|---|---|
| `OutgoingEnvelope.Topic` | transport SPI | A field. Nothing in the stager or the relay sets it. |
| `SenderDescriptor.TopicTemplate`, `SubscriptionDescriptor.TopicPatterns` | transport SPI | Fields. The host does not fill them. |
| `ConsumerMode` (`Competing`, `ConsumerGroup`, `ShareGroup`, `Broadcast`) | transport SPI | `SubscriptionDescriptor.Mode` defaults to `Competing`. The in-memory, Service Bus and Storage Queues transports throw when a subscription asks for any other mode. The error names the subscription and the mode. |
| `SubscriptionOptions` | [consumer host](/guide/messaging/consumer-host) | Has no setting for a mode or a topic pattern, so the host never asks for one. |

## Not built

- `PublishToTopicAsync`, topic templates, runtime topics and topic governance in the manifest.
- Subscribing to topic patterns, and broker-side filtering through topics.
- `BroadcastToInstancesAsync` and per-instance subscriptions.

See the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md). To fan an event out to several services today, register one subscription per consuming service on the destination of the contract; each uses its own consumer name and its own queue on the broker.

## Related

- [Routing](/guide/messaging/routing)
- [Transports and the conformance kit](/guide/messaging/transports-and-conformance)
