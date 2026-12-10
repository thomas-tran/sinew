---
title: Transports and the conformance kit
description: The transport SPI and the conformance kit every adapter passes.
type: concept
area: messaging
verified: 5457b84
---

# Transports and the conformance kit

::: info Status
Built and tested: the SPI, the conformance kit, and the in-memory, Azure Storage Queues, Azure Service Bus and RabbitMQ transports. Not verified: any Azure transport against the real service (fake clients, an in-process emulation and the Service Bus emulator only where stated on the transport page), and RabbitMQ against anything but a single-node container.
:::

A transport moves envelopes between your service and a broker. The framework owns delivery guarantees (outbox, inbox, retries); an adapter only reports what its broker does natively and passes messages through. Design background is in [transport SPI](/design/transport-spi).

## The SPI

| Type | Role |
|---|---|
| `ITransport` | Creates senders and receivers and reports `TransportCapabilities`. |
| `ITransportSender` | `SendBatchAsync` returns when the broker accepted every envelope. It throws `SendBatchException` when it knows which envelopes failed; any other exception means the outcome of the whole batch is unknown. |
| `IReceiver` | `StartAsync`, then messages arrive at the `IMessageSink`. `StopAsync` waits for in-flight messages, then returns the rest to the broker. |
| `IMessageSink` | Gets an `IncomingEnvelope` and returns a `SettlementDecision`: complete, retry later (with a delay), reject (with a reason) or deferred. An exception means "not settled": the broker redelivers. |

Delivery is per message. `IncomingEnvelope.DeliveryCount` starts at 1 and grows with every redelivery. A `MessageConsumer` is the sink most services use ([consumer and inbox](/guide/messaging/consumer-and-inbox)).

## In-memory transport

`Sinew.Transport.InMemory` keeps queues in process, for tests and local development. Messages are lost when the process ends. It supports per-message settlement, redelivery with an increasing delivery count, a limit on in-flight messages per subscription (`MaxInFlight`), delayed redelivery driven by the `TimeProvider`, and a drain on `StopAsync`. It declares `SingleActiveConsumer` ordering (one receiver per ordered queue), and no native deduplication or dead-letter queue. Rejected messages are kept in `InMemoryTransport.Rejected` for inspection, and every settlement with its description and properties in `Settlements`. `InMemoryTransportOptions.MaxMessageBytes` (1 MiB) bounds a message.

## Conformance kit

`Sinew.Testing.Conformance` holds abstract test classes. Derive `TransportConformanceTests` in your adapter's test project, implement `CreateTransportAsync`, and the cases run against your adapter. The package also holds the store kit (`StoreConformanceTests` and the optional receipt, recurring, quarantine and retention classes), which a message store derives in the same way ([stores](/guide/stores/)).

| Case | What it checks |
|---|---|
| CK-T01 | Every attribute, extension and the payload bytes arrive unchanged. |
| CK-T02 | A batch is accepted whole and delivered in order (one message in flight). |
| CK-T03 | A message at the largest size the transport declares is delivered. |
| CK-T04 | Complete, reject and retry-later end or delay redelivery as asked; a deferred message is settled later through its handle; settlement details (description and properties) do not change the outcome. |
| CK-T05 | A consumer that fails before settling gets the message again with a higher delivery count. |
| CK-T06 | An ordered subscription is either refused with `NotSupportedException` or delivers in send order. |

The kit covers a subset of the design's cases. Not covered: ordering across several consumers, native deduplication, lease renewal, broker-side filtering, dead-lettering, drain on stop and backpressure under load. (The in-memory transport has its own tests for drain and in-flight limits.) An adapter must declare only the capabilities the kit verifies.

The in-memory transport passes the kit on `net10.0` and `net11.0`. The Azure Storage Queues transport passes it against Azurite, and the Azure Service Bus transport against a fake client and, in the opt-in emulator run, against the Service Bus emulator. The transports for Kafka, RabbitMQ and the other brokers on the [transports](/guide/transports/) pages are not built.
