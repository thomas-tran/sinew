---
title: Routing
description: How a message reaches a destination today (one declared destination per contract on one transport) and which routing features are not built.
type: design
area: messaging
verified: af13b92
---

# Routing

::: info Status
Built and tested on net10.0 and net11.0: a destination chosen per contract with `AddContract`, one transport per service, and a wire profile per destination. Not built: route patterns, several transports in one service, route options, startup capability checks, `explain`, and topic templates. Verified against: the in-memory transport, the Service Bus fake client and the Storage Queues behaviour tests. Decision record: [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

Routing decides which queue or topic a message is sent to. Today the answer is fixed when you register the contract. This page says exactly what exists, so you do not look for options that are not there.

## Context

Feature code never names a broker. It publishes an event; the contract registration says where the event goes. A **destination** is a logical name (for example `orders.events`). Because there is one transport per service, the destination is also the physical queue or topic name that the transport uses.

## What exists

| Setting | Where | Effect |
|---|---|---|
| `AddContract<T>(typeInfo, destination, ...)` | [`SinewMessagingBuilder`](/guide/messaging/envelope-and-contracts) | Every message of type `T` is staged for, and sent to, `destination`. Required argument. |
| `Subscribe(destination, consumer, ...)` | [consumer host](/guide/messaging/consumer-host) | Receives what is sent to `destination`. The destination must match the one given to `AddContract`. |
| `UseWireProfile(destination, profile)` | [wire profiles](/guide/messaging/wire-profiles-and-interop) | How envelopes map to broker properties for that destination, on the send side and the receive side. |
| `PublishDirect(destination)` | [direct publish](/guide/messaging/direct-publish) | Events of that destination skip the outbox. |
| `UseInMemoryTransport`, `UseAzureServiceBus`, `UseAzureStorageQueues` | [transports](/guide/messaging/transports-and-conformance) | The one transport of the service. Each call registers a single `ITransport`. |

The relay and the direct publisher create a sender per destination, with `Route` and `Destination` set to the same string.

## Not built

- Patterns such as `payments.*`, and routing by message name.
- More than one transport in a service (for example Kafka for streams and Service Bus for commands).
- Per-route options, startup capability checks and a way to print the resolved route.
- Topic templates and runtime topics: see [topics and broadcast](/guide/messaging/topics-and-broadcast).

These are listed in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md). Do not rely on them.

## Limits

An unknown destination is not checked against the broker at registration: the transport reports it when the first send or receive happens. Not verified: the exact error text for each broker.

## Related

- [Envelope and contracts](/guide/messaging/envelope-and-contracts)
- [Transports and the conformance kit](/guide/messaging/transports-and-conformance)
- [Transport design](/design/transport-spi)
