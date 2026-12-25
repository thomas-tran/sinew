---
title: Transports
description: What a Sinew transport is, which are built, what each declares, and how the framework covers what a broker lacks.
type: concept
area: transports
verified: 5457b84
---

# Transports

::: info Status
Built. Tested on .NET 10 and .NET 11: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [Azure Event Hubs](/guide/transports/azure-event-hubs), [RabbitMQ](/guide/transports/rabbitmq), [in-memory](/guide/transports/in-memory) and the [Azure Functions trigger adapter](/guide/transports/azure-functions). Verified against: a fake client (Service Bus), the Service Bus and Event Hubs emulators, Azurite, a RabbitMQ 4.1.8 container, and the transport conformance kit. Not verified: any real Azure service, Entra ID sign-in, a RabbitMQ cluster or managed broker, throughput and cost. Kafka, Amazon SQS and SNS, Google Pub/Sub, Dapr and database queues are not built. [MQTT](/guide/transports/mqtt) works through RabbitMQ; there is no MQTT transport. Decision records: [ADR M7](/adr/M7-azure-storage-queues), [ADR M12](/adr/M12-azure-service-bus-and-functions), [ADR M17](/adr/M17-rabbitmq-transport).
:::

A transport is the adapter between Sinew and a message broker. It moves envelopes and says what the broker does natively. Sinew supplies the guarantees the broker lacks, so the same outbox, inbox and consumer code runs on every transport. Read this page to choose a transport and to understand what each one promises.

## Definition

A transport is an implementation of `ITransport` in `Sinew.Messaging`: it creates senders (`ITransportSender`) and receivers (`IReceiver`) and publishes a `TransportCapabilities` record. A capability is something the broker does natively; see the [glossary](/reference/glossary).

## Context

The relay reads committed outbox rows and calls a sender. The consumer host starts one receiver per subscription and calls the consumer for each message. The transport sits between the two and the broker. Without it nothing leaves the outbox: the messaging builder refuses to start unless an `ITransport` is registered. The interfaces are in [Transport SPI design](/design/transport-spi); the guarantees are in [Outbox and relay](/guide/messaging/outbox-and-relay) and [Consumer and inbox](/guide/messaging/consumer-and-inbox).

A host has one `ITransport`. Routing messages to several brokers from one host is not built.

## Concepts

### Capabilities

`TransportCapabilities` has these members. The host reads them at start.

| Member | Meaning |
|---|---|
| `Settlement` | `PerMessage`, `Offset` or `AtMostOnce` |
| `Ordering` | `None`, `PartitionKey`, `MessageGroup` or `SingleActiveConsumer` |
| `NativeDeduplication`, `DeduplicationWindow` | The broker drops duplicate sends inside a window |
| `NativeDelayedDelivery`, `MaxDelay` | The broker can hold a message until a time, and for how long |
| `NativeDeadLetter` | The broker has a dead-letter destination |
| `LeaseRenewal` | A per-message lease can be extended while a handler runs |
| `MaxMessageBytes` | The largest accepted message |
| `BrokerSideFiltering` | Subscriptions can filter by topic at the broker |
| `PerKeyOrderingAcrossConsumers` | Per-key order holds with competing consumers |
| `MaxBatchSize` | The most messages one receiver can hold unsettled; `null` when unknown |

A transport should declare only what the conformance kit can verify.

### What the built transports declare

| Capability | Service Bus | Storage Queues | Event Hubs | RabbitMQ | In-memory |
|---|---|---|---|---|---|
| Settlement | Per message | Per message | Offset | Per message | Per message |
| Ordering | `MessageGroup` only when a destination is mapped with sessions, otherwise `None` | `None` | `PartitionKey` | `SingleActiveConsumer` | `SingleActiveConsumer` |
| Native deduplication | Only when `DuplicateDetectionWindow` is set | No | No | No | No |
| Native delay | Yes | Yes, up to 7 days | No (retries wait in memory) | No (retries use TTL queues) | No |
| Lease renewal | Yes | Yes | No | No | No |
| Message size | 256 KiB default option | 49152 bytes | 1 MiB default option | 16 MiB default option | 1 MiB default option |
| Topics and fan-out | Topics with one subscription per consumer | No | One consumer group per consumer | Fan-out exchange with one queue per consumer | No |
| Broker-side filtering | No | No | No | No | No |

Dead letters differ in practice. Service Bus dead-letters a rejected message with its reason. RabbitMQ keeps it in `<queue>.dead`, with the reason in headers. Storage Queues deletes it. Event Hubs skips it: the event stays until its retention ends. The in-memory transport records it in `Rejected`. Check the Service Bus size against your tier.

### Who owns the guarantee

The framework owns the guarantee; a native feature only saves work. Duplicates are removed by the inbox even when the broker also deduplicates. Dead letters are recorded in the database [quarantine](/guide/durability/quarantine) when it is enabled. Long schedules stay in the store. A message above the transport limit fails the send, unless a [claim check](/guide/durability/claim-check) store is registered.

## How it works

1. The unit of work commits business rows and outbox rows in one transaction. Atomic.
2. The relay claims rows and calls `SendBatchAsync` on the sender. At least once: a lost acknowledgement means the batch is sent again with the same message ID.
3. The broker holds the message. Duplicate detection, scheduling and dead-lettering are the broker's where declared.
4. The receiver calls the consumer with an `IncomingEnvelope`. The consumer runs the handler and its inbox record in one store transaction.
5. The consumer returns a settlement decision: complete, retry later (with a delay) or reject. The transport applies it to the broker. If the lock was already lost, the adapter counts it as `sinew.consumer.lease.lost` and the broker redelivers.

See the [Aspire shop order sequence](/diagrams/09b-aspire-shop-order-sequence.html) for one order through the outbox, the queue and the inbox on Storage Queues. A dedicated transport diagram is not written yet.

### Startup checks

The consumer host refuses to start a subscription when:

- it is ordered by key and the transport declares `OrderingModel.None`;
- a batch subscription holds more messages than `MaxBatchSize` allows.

Each transport adds its own refusals (topic patterns, consumer modes other than competing, ordering without sessions). They are listed on its page. [`sinew topology`](/guide/diagnostics#topology) lists the entities a service uses and the rights each identity needs, and creates nothing: create broker entities with your own infrastructure templates, or let a transport that offers it create missing ones.

## Using it

Registration is one call on the messaging builder, inside `AddSinewMessaging`:

- `UseInMemoryTransport(name = "memory")`
- `UseAzureStorageQueues(connectionString or clientFactory, configure, name = "storage-queues")`
- `UseAzureServiceBus(namespace, credential, configure, name = "service-bus")` and `UseAzureServiceBusEmulator(...)`
- `UseAzureEventHubs(namespace, checkpointContainerUri, credential, configure, name = "event-hubs")` and `UseAzureEventHubsEmulator(...)`
- `UseRabbitMq(uri or connectionFactory, configure, name = "rabbitmq")`

Compiled examples are on each transport page. Configuration is code; there is no `Sinew:Transports` configuration section.

## Configuration

Options are per transport; each page lists them with defaults and ranges. There are no shared transport options beyond the capabilities above.

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Broker unavailable | The relay backs off; rows stay in the outbox | Nothing committed is lost | `sinew.outbox.oldest_age` grows | Restore the broker |
| Send outcome unknown (timeout) | The relay sends the batch again | At least once; the inbox removes duplicates | `sinew.relay.resent` | None |
| Partial batch failure | `SendBatchException` names the failed indexes; accepted rows are marked sent | Prefix rule: order within a key holds | Retries on the failed rows | Check the broker error |
| Message over the transport limit | The send fails with its size | The row blocks its shard until it can fit | `sinew.relay.shards.failing` above 0 | Shrink the payload or register a [claim check](/guide/durability/claim-check) store |
| Lock or lease lost | The handler token is cancelled; the settlement does nothing | The broker redelivers; the inbox absorbs it | `sinew.consumer.lease.lost` | Raise the lock or shorten the handler |
| Receiver loop dies | The host replaces the receiver if it implements `IFaultReportingReceiver` | Delivery resumes | `sinew.receiver.restarts` | Read the logged exception |

## Security considerations

Service Bus takes a namespace host name and signs in with Entra ID (`DefaultAzureCredential` unless you pass a credential). Its only connection-string entry point is for the emulator and refuses a string without `UseDevelopmentEmulator=true`. Event Hubs does the same, and takes a container URI for its checkpoints. Storage Queues takes a connection string, or a client factory for a credential. RabbitMQ takes an AMQP URI, which carries the password, or a connection factory: read it from a secret store, and use `amqps://` over any network you do not control. Headers travel as broker properties, so do not put secrets in them. Message-body encryption is separate: [encryption](/guide/security/encryption).

## Limits and non-goals

- One transport per host; no per-route transport.
- No topic filters, per-instance broadcast or ordering from contracts.
- Not built: Kafka, Amazon SQS and SNS, Google Pub/Sub, Dapr, database queues, and an MQTT transport. Their pages say so.
- Nothing was run against a real Azure service. No throughput, latency or cost figure exists.

## Operations

Transport metric: `sinew.consumer.lease.lost` (tags `messaging.system`, `messaging.destination.name`) from Service Bus, Storage Queues, Event Hubs and RabbitMQ. Storage Queues, Event Hubs and RabbitMQ also feed `sinew.consumer.backlog` through `IBacklogReportingReceiver`. Relay, consumer and receiver signals are in [Observability](/guide/observability).

## Compare and choose

| Need | Use |
|---|---|
| Topics, per-key order, native duplicate detection, dead-lettering | [Service Bus](/guide/transports/azure-service-bus) |
| A cheap Azure queue and the limits are acceptable | [Storage Queues](/guide/transports/azure-storage-queues) |
| A stream that several services read at their own pace | [Event Hubs](/guide/transports/azure-event-hubs) |
| RabbitMQ is the broker you run, or you need a cloud-neutral one | [RabbitMQ](/guide/transports/rabbitmq) |
| Functions hosts the consumer | [Functions trigger](/guide/transports/azure-functions) with Service Bus |
| Devices publish over MQTT | [RabbitMQ with its MQTT plugin](/guide/transports/mqtt) |
| Tests and local runs | [In-memory](/guide/transports/in-memory) |
| Any other broker | Not built. Write an adapter against [the SPI](/design/transport-spi) and run the kit |

## Conformance kit

`TransportConformanceTests` in `Sinew.Testing.Conformance` is an abstract class an adapter test derives from. Its cases: CK-T01 envelope round trip, CK-T02 batch order, CK-T03 message at the size limit, CK-T04 complete, retry, reject, deferred and settlement details, CK-T05 redelivery after a failure with a higher delivery count, CK-T06 ordered subscription refused or delivered in send order. The later cases in the design page are not built.

## Related

- [Transport SPI design](/design/transport-spi)
- [Transports and conformance](/guide/messaging/transports-and-conformance)
- [Cloud platforms: Azure](/guide/cloud/azure)
- [Observability](/guide/observability)
