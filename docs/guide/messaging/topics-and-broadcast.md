---
title: Topics and broadcast
description: What exists for topics and broadcast delivery (the SPI fields only, no transport uses them) and what is not built.
type: design
area: messaging
verified: 5457b84
---

# Topics and broadcast

::: info Status
Not built: publishing to a topic, subscribing by topic pattern, and broadcast to every instance. The transport contracts carry fields for topics and for a broadcast consumer mode, and the topic field is written on the wire envelope type, but no transport routes by a topic and none accepts a broadcast subscription. Built: a fan-out destination, where each consumer of one destination gets its own copy, on Azure Service Bus (a topic with a subscription per consumer) and RabbitMQ (a fan-out exchange with a queue per consumer); see [transports](/guide/transports/). Verified against: the source of `TransportContracts.cs` and the four transports (in-memory, Service Bus, Storage Queues, RabbitMQ).
:::

A topic would let a subscriber receive part of a stream by pattern, and broadcast would let every running instance of a service receive a control message. Neither works today. A fan-out destination, which gives each consumer service a copy of every message sent to the destination, does work on two transports. This page records what is in the code so you can tell a feature from a field.

## What exists in the code

| Item | Where | State |
|---|---|---|
| `OutgoingEnvelope.Topic` | transport SPI | Carries `StageOptions.Subject` (the envelope `subject`), which is null unless the caller sets it. No transport routes by it. |
| `SenderDescriptor.TopicTemplate`, `SubscriptionDescriptor.TopicPatterns` | transport SPI | Fields. Nothing fills them. The in-memory transport throws when `TopicPatterns` is not empty. |
| `ConsumerMode` (`Competing`, `ConsumerGroup`, `ShareGroup`, `Broadcast`) | transport SPI | `SubscriptionDescriptor.Mode` defaults to `Competing`. The in-memory, Service Bus, Storage Queues and RabbitMQ transports throw `NotSupportedException` when a subscription asks for any other mode. |
| `SubscriptionOptions` | [consumer host](/guide/messaging/consumer-host) | Has no setting for a mode or a topic pattern, so the host never asks for one. |

## Not built

- `PublishToTopicAsync`, topic templates, runtime topics and topic governance in the manifest.
- Subscribing to topic patterns, and broker-side filtering through topics.
- `BroadcastToInstancesAsync` and per-instance subscriptions.

See the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md). To fan an event out to several services today, map the destination to a Service Bus topic with `Topic(...)`, or to a RabbitMQ fan-out exchange with `Exchange(...)`: each consumer name then reads its own subscription or queue. On the in-memory and Storage Queues transports, every consumer of a destination reads the same queue and the consumers compete for its messages.

## Related

- [Routing](/guide/messaging/routing)
- [Transports and the conformance kit](/guide/messaging/transports-and-conformance)
