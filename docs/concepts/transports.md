---
title: Transports
description: What a transport is, how it reports what its broker does natively, and which guarantees Sinew supplies when the broker does not.
type: concept
area: transports
verified: 5457b84
---

# Transports

::: info Status
Built. Tested on .NET 10 and .NET 11: the transport SPI, the conformance kit (cases CK-T01 to CK-T06), and the in-memory, Azure Service Bus, Azure Storage Queues, Azure Event Hubs and RabbitMQ transports and the Azure Functions trigger adapter. Verified against: the in-memory transport, Azurite 3.38.0, a fake Service Bus client, the Service Bus emulator 2.0.1, the Event Hubs emulator 2.2.1 and a RabbitMQ 4.1.8 container. Not verified: a real Service Bus namespace, a real storage account, Entra ID, a Functions host, a RabbitMQ cluster. Not built: Kafka, SQS and Pub/Sub transports, routing to several brokers from one host. Decision records: [ADR M7](/adr/M7-azure-storage-queues), [ADR M12](/adr/M12-azure-service-bus-and-functions), [ADR M17](/adr/M17-rabbitmq-transport).
:::

A transport is the adapter between Sinew and a message broker. You choose one per host. It moves envelopes and says what the broker does natively. See also [Transports](/guide/transports/), the guide page that lists each built transport and what it declares.

## Definition

A **transport** is an implementation of `ITransport` in `Sinew.Messaging`. It creates senders (`ITransportSender`) and receivers (`IReceiver`) and publishes a `TransportCapabilities` record. A **capability** is something the broker does natively, such as ordering or delayed delivery. See the [glossary](/reference/glossary).

## Context

The [relay](/concepts/relay) reads committed outbox rows and calls a sender. The consumer host starts one receiver per subscription and calls the [consumer](/concepts/inbox-and-idempotency) for each message. The transport sits between those two and the broker. Without a transport nothing leaves the outbox: the messaging builder refuses to start unless an `ITransport` is registered. A host has one transport.

## Concepts

### Capabilities

| Member | Meaning |
|---|---|
| `Settlement` | `PerMessage`, `Offset` or `AtMostOnce` |
| `Ordering` | `None`, `PartitionKey`, `MessageGroup` or `SingleActiveConsumer` |
| `NativeDeduplication`, `DeduplicationWindow` | The broker drops duplicate sends inside a window |
| `NativeDelayedDelivery`, `MaxDelay` | The broker holds a message until a time, up to a limit |
| `NativeDeadLetter` | The broker has a dead-letter destination |
| `LeaseRenewal` | A per-message lease can be extended while a handler runs |
| `MaxMessageBytes` | The largest accepted message |
| `BrokerSideFiltering`, `PerKeyOrderingAcrossConsumers` | Topic filtering at the broker, per-key order with competing consumers |
| `MaxBatchSize` | The most messages one receiver can hold unsettled; null when unknown |

A transport must declare only what the conformance kit can verify.

### Who owns the guarantee

The framework owns it; a native feature only saves work. The inbox removes duplicates even when the broker also deduplicates. Rejected messages can be recorded in the database quarantine. Long schedules stay in the store.

### What the built transports declare

| Capability | Service Bus | Storage Queues | RabbitMQ | In-memory |
|---|---|---|---|---|
| Settlement | Per message | Per message | Per message | Per message |
| Ordering | `MessageGroup`, only for a destination mapped with sessions; otherwise `None` | `None` | `SingleActiveConsumer` | `SingleActiveConsumer` |
| Native deduplication | Only when `DuplicateDetectionWindow` is set | No | No | No |
| Native delay | Yes | Yes, up to 7 days | No (retries use TTL queues) | No |
| Lease renewal | Yes | Yes | No | No |
| Message size | 256 KiB by default option | 49152 bytes | 16 MiB by default option | 1 MiB by default option |
| Topics and fan-out | Topics, one subscription per consumer | No | Fan-out exchange, one queue per consumer | No |

## How it works

1. The relay hands a batch to `SendBatchAsync`. The call returns when the broker accepted every envelope. At least once.
2. A failure that identifies the failed envelopes throws `SendBatchException`; the relay keeps the accepted prefix. Any other exception means the outcome of the whole batch is unknown and the batch is sent again.
3. A receiver delivers each message to the sink with a delivery count that starts at 1 and grows on redelivery.
4. The sink returns a decision: complete, retry later with a delay, reject with a reason, or deferred. An exception means not settled and the broker redelivers.
5. On stop, the receiver waits for messages in flight, then returns the rest to the broker.

The picture below shows the transport as the queue between three services in the Aspire shop.

![Containers of the Aspire shop: three services each with a PostgreSQL database, connected through Azurite queues that carry OrderPlaced, the saga and writer queues, and the stock requests and answers.](/diagrams/09a-aspire-shop-containers.svg)

<DiagramInteractive name="09a-aspire-shop-containers" />

### Reading the diagram

Boxes are the shopper and operator (external), the three backend services, PostgreSQL, the Azurite queue emulator and the AppHost that starts them. Arrows are calls or messages. Take away that services talk to each other only through the queue and each owns its database.

| Component | Role | Owner | Data it holds |
|---|---|---|---|
| order-api | Takes orders, publishes `OrderPlaced` | Orders | `ordersdb` |
| notifications | Runs the order saga and writer queues | Notifications | `notificationsdb` |
| inventory | Answers reserve and release requests | Inventory | `inventorydb` |
| Azurite (Storage Queues) | The transport | Platform | Messages in flight |
| AppHost | Starts all of the above | Platform | None |

Trust boundaries: the shopper and operator are outside; queue access and database access are credentials the services hold. Out of scope: the real Azure services, which were not tested.

## Using it

Register a transport on the messaging builder next to the store. For Service Bus, with a managed identity:

<<< @/../samples/DocSamples/ServiceBus.cs#register-service-bus{csharp}

If your topology already exists, say so; Sinew then creates nothing:

<<< @/../samples/DocSamples/ServiceBus.cs#existing-topology{csharp}

## Configuration

| Option | Default | Effect |
|---|---|---|
| `AzureServiceBusOptions.Topology` | `Existing` | `Existing` checks entities at start; `CreateMissing` creates; `ExistingUnchecked` skips the check |
| `AzureServiceBusOptions.MaxMessageBytes` | 256 KiB | Size limit declared; check it against your tier |
| `AzureServiceBusOptions.MaxDeliveryCount` | 10 | Broker delivery count before dead-letter |
| `AzureServiceBusOptions.LockRenewInterval`, `LockDuration` | 20 s, 60 s | Lock renewal while a handler runs |
| `AzureStorageQueuesOptions.VisibilityTimeout` | 30 s | Time a message is hidden while handled |
| `AzureStorageQueuesOptions.CreateQueuesIfMissing` | true | Create queues at start |
| `AzureStorageQueuesOptions.MinPollInterval`, `MaxPollInterval` | 100 ms, 2 s | Polling backoff |

Each transport page lists every option: [Service Bus](/guide/transports/azure-service-bus), [Storage Queues](/guide/transports/azure-storage-queues). See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Broker unavailable | Relay releases the batch and backs off | Nothing lost | `sinew.relay.shards.backing_off` | Restore the broker |
| Message above the size limit | The send fails (`SendBatchException`, prefix rule); unless a [claim check](/guide/durability/claim-check) store is registered | The outbox row blocks its shard until fixed | An exception from the sender | Reduce the payload or register the store |
| Lock lost while handling | Counts the loss; the broker redelivers | The inbox removes the duplicate | `sinew.consumer.lease.lost` | Shorten the handler or renew |
| Ordered subscription on a transport that cannot order | Host refuses to start | Nothing runs unordered | A startup error | Use sessions or partitions |
| Missing Service Bus entity in `Existing` mode | Startup check names it | Nothing runs | `ServiceBusTopologyException` | Create it or use `CreateMissing` |
| A receiver dies after start | Restarted with doubling backoff | Delivery resumes | `sinew.receiver.restarts` | Check `ReceiversHealthCheck` |

## Security considerations

Use workload identity: `UseAzureServiceBus` takes a namespace and a `TokenCredential` and defaults to `DefaultAzureCredential`. Give the relay send rights only and each consumer receive rights only on its entities. The envelope is plaintext on the broker unless the contract is encrypted. Storage Queues deletes a rejected message and keeps no reason; the in-memory transport keeps it in `Rejected` with its reason (`RejectedMessage.Reason`). The consumer's quarantine can keep a copy in the database.

## Limits and non-goals

A host has one transport. Storage Queues cannot order, deduplicate or dead-letter, and a message above 49152 bytes fails. Service Bus ordering needs a session destination and the relay does not mark routes as ordered. Native AOT is claimed for the in-memory and Azure Storage Queues transports and not for Service Bus, Functions or RabbitMQ; see [Supported .NET versions](/introduction/target-frameworks#native-aot-and-trimming). Not verified: any real Azure service.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.consumer.lease.lost` (`messaging.system`, `messaging.destination.name`) | Locks lost while handling |
| Counter, gauge | `sinew.receiver.restarts`, `sinew.receiver.running` | Receiver supervision |
| Gauge | `sinew.consumer.backlog`, `sinew.consumer.in_flight` | Waiting and in-flight messages, where the transport reports them |
| Health check | `ReceiversHealthCheck` | Unhealthy when a receiver is waiting to be replaced |

Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| If you need | Use |
|---|---|
| Tests and local development | In-memory |
| Cheap queues, no ordering or topics | Azure Storage Queues |
| Topics, dead-letter reasons, sessions for ordering | Azure Service Bus |
| RabbitMQ is the broker you run, or you need a cloud-neutral one | RabbitMQ |
| Functions with a Service Bus trigger | The Functions adapter |
| Kafka, SQS, Pub/Sub | Not built |

## Related

- [Choosing a transport](/guide/transports/), [transports and conformance](/guide/messaging/transports-and-conformance)
- [Transport SPI design](/design/transport-spi)
- [ADR M7](/adr/M7-azure-storage-queues), [ADR M12](/adr/M12-azure-service-bus-and-functions)

## Next steps

Read [stores](/concepts/stores). To run on a real queue, follow [tutorial 6](/tutorials/run-on-azure-queues).
