---
title: Routing
description: How a message reaches a destination today (one declared destination per contract on one transport) and which routing features are not built.
type: design
area: messaging
verified: 5457b84
---

# Routing

::: info Status
Built. Tested on .NET 10 and .NET 11: a destination chosen per contract with `AddContract`, one transport per service, and a wire profile per destination. Not built: route patterns, several transports in one service, route options, per-route capability checks at startup, printing the resolved transport route, and topic templates. The built `sinew explain` prints a route's access and pipeline stages, not its transport. Verified against: the in-memory transport, the Service Bus fake client and the Storage Queues behaviour tests. Decision record: [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

Routing decides which queue or topic a message is sent to. Today the answer is fixed when you register the contract. This page says exactly what exists, so you do not look for options that are not there.

## Context

Feature code never names a broker. It publishes an event; the contract registration says where the event goes. A **destination** is a logical name (for example `orders.events`). The transport turns it into a physical queue or topic. By default the physical name is the destination itself. The Service Bus transport maps a destination to a queue or topic with `Queue(...)` and `Topic(...)`, and the Storage Queues transport has `QueueNamePrefix` and `QueueNames`.

## What exists

| Setting | Where | Effect |
|---|---|---|
| `AddContract<T>(typeInfo, destination, ...)` | [`SinewMessagingBuilder`](/guide/messaging/envelope-and-contracts) | Every message of type `T` is staged for, and sent to, `destination`. Required argument. |
| `Subscribe(destination, consumer, ...)` | [consumer host](/guide/messaging/consumer-host) | Receives what is sent to `destination`. Registration throws when no registered contract uses that destination. |
| `UseWireProfile(destination, profile)` | [wire profiles](/guide/messaging/wire-profiles-and-interop) | How envelopes map to broker properties for that destination, on the send side and the receive side. |
| `PublishDirect(destination)` | [direct publish](/guide/messaging/direct-publish) | Events of that destination skip the outbox. Registration throws when no registered contract uses that destination. |
| `UseInMemoryTransport`, `UseAzureServiceBus`, `UseAzureStorageQueues`, `UseRabbitMq` | [transports](/guide/messaging/transports-and-conformance) | The one transport of the service. Each call registers a single `ITransport`. |

The relay and the direct publisher create a sender per destination, with `Route` and `Destination` set to the same string.

## Not built

- Patterns such as `payments.*`, and routing by message name.
- More than one transport in a service (for example Kafka for streams and Service Bus for commands).
- Per-route options, per-route capability checks at startup and a way to print the resolved transport route. The built `sinew explain` prints a route's access and pipeline stages only.
- Topic templates and runtime topics: see [topics and broadcast](/guide/messaging/topics-and-broadcast).

These are listed in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md). Do not rely on them.

## Limits

Registration checks a destination only against the registered contracts, not against the broker. What the transport does with a destination that does not exist depends on the transport: the Storage Queues transport creates the queue when it opens a sender or receiver, and the Service Bus transport checks entities at host start in its default `Existing` topology mode ([Azure Service Bus](/guide/transports/azure-service-bus)). Not verified against a real broker.

## Related

- [Envelope and contracts](/guide/messaging/envelope-and-contracts)
- [Transports and the conformance kit](/guide/messaging/transports-and-conformance)
- [Transport design](/design/transport-spi)
