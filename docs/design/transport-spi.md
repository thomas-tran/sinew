---
title: Transport SPI design
description: The plug-in boundary between Sinew and a broker, as built, with the contract rules, capability semantics and the conformance cases that exist.
type: design
area: transports
verified: 5457b84
---

# Transport SPI design

::: info Status
Built. Tested on .NET 10 and .NET 11: the interfaces in `src/Sinew.Messaging/Transport/TransportContracts.cs`, five adapters (Service Bus, Event Hubs, Storage Queues, RabbitMQ, in-memory) and conformance cases CK-T01 to CK-T06. Verified against: the kit on a fake client, the Service Bus and Event Hubs emulators, Azurite, RabbitMQ in a container and the in-memory transport. Not verified: any real Azure service. Not built: the earlier design's `ProvisionAsync`, header mapping inside the adapter (the wire profile maps headers before the adapter sees them), `IPartitionAwareSink`, conformance cases CK-T07 to CK-T23, and adapters for every other broker. Decisions: [ADR M7](/adr/M7-azure-storage-queues), [ADR M12](/adr/M12-azure-service-bus-and-functions), [ADR M17](/adr/M17-rabbitmq-transport), [ADR M20](/adr/M20-azure-event-hubs-transport).
:::

The transport SPI is the plug-in boundary between Sinew and a broker. An adapter moves envelopes and reports what its broker does natively. The framework owns delivery guarantees. Passing the conformance kit is what "pluggable" means here.

## Context

Adapters sit below the [relay](/design/relay) (senders) and the [consumer host](/design/consumer-host) (receivers). User-facing pages: [Transports](/guide/transports/).

## Constraints

- Deduplication, retries, ordering across competing consumers and dead-letter records are framework concerns. Adapters expose native features and implement no policy.
- Adapters move bytes and headers; serialisation is in [envelope and codecs](/design/envelope-and-codecs).
- Adapters are NuGet packages referenced at build time, with no runtime plug-in loading.
- An adapter never claims more than its service does; a configuration that needs more fails when the sender or receiver is created.

## Decision: the contracts

Verified against `TransportContracts.cs`:

| Type | Members |
|---|---|
| `ITransport` | `Name`, `Capabilities`, `CreateSenderAsync(SenderDescriptor, ct)`, `CreateReceiverAsync(SubscriptionDescriptor, IMessageSink, ct)`. There is no `ProvisionAsync` |
| `ITransportSender` | `SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope>, ct)`. Returns when every envelope is accepted. `SendBatchException(FailedIndexes)` when some were not and the adapter knows which; any other exception means the outcome is unknown for the whole batch |
| `IReceiver` | `StartAsync`, `StopAsync(DrainOptions, ct)` |
| `IFaultReportingReceiver` (optional) | `Faulted`: completes with the exception when the delivery loop died; the host then replaces the receiver |
| `IBacklogReportingReceiver` (optional) | `GetBacklogAsync`: approximate messages waiting |
| `ITransportTopology` (optional) | On the transport. `DescribeSender` and `DescribeReceiver` name the broker entities behind a route or a subscription and the right each needs, without connecting; `MessagingTopology` uses them ([ADR T1](/adr/T1-topology-and-environment-check)). Service Bus, Storage Queues and RabbitMQ implement it |
| `IMessageSink` | `OnMessageAsync(IncomingEnvelope, ct)` returns a `SettlementDecision` |
| `IReceivedMessage` | `CompleteAsync`, `RetryLaterAsync(delay)`, `RejectAsync(reason)`, `RenewLeaseAsync`, and `SettleAsync(decision)` as a default interface member that carries description and properties where the broker can |

`OutgoingEnvelope` carries a string `MessageId`, `Type`, `Source`, `Tenant`, `OrderingKey`, `Topic`, `DeliverAt`, `ExpiresAt`, `ContentType`, `Headers`, `Payload`, and optional `Subject` and `CorrelationId`. `IncomingEnvelope` carries raw `Headers`, `Payload`, `Partition`, `Offset`, `DeliveryCount` (from 1), `EnqueuedAt`, native ID, correlation, subject and content type, and `Received`. `SettlementKind` is `Complete`, `RetryLater`, `Reject` or `Deferred`. `DrainOptions(Timeout, RetryUnfinished = true)`.

### Contract rules for adapters

1. Bytes unchanged: the payload is sent exactly as given.
2. Prefix rule: if envelope i is not accepted, none after it in the batch is reported accepted.
3. Receive order: calls for one source start in broker order; concurrency up to `MaxInFlight` is allowed.
4. Settle only on instruction; `Deferred` means the host settles later.
5. Back-pressure: stop fetching when `MaxInFlight` is reached.
6. A lock already lost at settlement is counted and logged, not thrown.
7. Honest capabilities: declare only what the kit verifies.

### Capability semantics

An adapter declares `TransportCapabilities` to say what its broker does. The framework reads two members today: `Ordering` and `MaxBatchSize`. The others are declared, checked by the conformance kit or used inside the adapter, and not read by the framework.

| Member | What the framework does with it |
|---|---|
| `Ordering` | The consumer host refuses an `OrderedByKey` subscription on a transport that declares `OrderingModel.None`, at start |
| `MaxBatchSize` | The host refuses a batch subscription that would hold more messages than this (`MaxSize` times `MaxConcurrentBatches`). `null` means no limit. No built adapter sets it |
| `Settlement`, `PerKeyOrderingAcrossConsumers`, `NativeDeduplication`, `DeduplicationWindow`, `BrokerSideFiltering`, `NativeDeadLetter` | Nothing. The inbox is the deduplication authority and quarantine is the framework's dead-letter record. Built adapters are all `PerMessage` |
| `NativeDelayedDelivery`, `MaxDelay` | Nothing. The relay does not pass `DeliverAt` to the sender: a delayed message waits in the outbox and is sent when due. A sender still honours `DeliverAt` when given one (Service Bus, Storage Queues) |
| `LeaseRenewal` | Nothing. The host calls `RenewLeaseAsync` on every message; an adapter that declares false does nothing |
| `MaxMessageBytes` | Used by the conformance case CK-T03. The in-memory and Storage Queues senders reject a larger message; the Service Bus sender leaves the check to the service |

## Options considered

The earlier design assumed a plan-and-provision model (`ProvisionAsync`, a topology export, startup capability planning for sharded publishing). The code chose smaller steps: each adapter validates its own topology when a sender or receiver is created (Service Bus `Existing` mode reads entities; Storage Queues validates names), and the host runs two capability checks (ordering and batch size). Sharded publishing as a fallback for transports without order is not built. The export came later, as a description the service writes ([ADR T1](/adr/T1-topology-and-environment-check)); it provisions nothing.

## Consequences

| Failure | Detection | Recovery | Invariant |
|---|---|---|---|
| Send outcome unknown | Exception other than `SendBatchException` | The relay sends the batch again | No loss; the inbox removes duplicates |
| Partial batch failure | `SendBatchException` | Only accepted rows are marked sent | Prefix rule |
| Lease cannot be renewed | `RenewLeaseAsync` throws | The failure is logged and the next tick tries again; if the lock is lost the broker redelivers and the settlement is counted, not thrown | No settle without commit |
| Unsupported configuration | Exception at sender or receiver creation | Startup fails with the reason | No silent misrouting |

## Invariants

- The host has one `ITransport`.
- Adapters never auto-complete a message.
- The message ID is unchanged on resend.

## Conformance kit

`TransportConformanceTests` (`Sinew.Testing.Conformance`) is abstract; an adapter's test class derives from it. The kit is a skeleton: ordering under failure, lease renewal, scale-out, outage and hostile ingress are not covered.

| ID | Case |
|---|---|
| CK-T01 | Envelope round trip keeps attributes and payload bytes |
| CK-T02 | Batch send delivers every message in order |
| CK-T03 | A message at the declared size limit is delivered |
| CK-T04 | Complete, retry later (not before the delay), reject, deferred, settlement details |
| CK-T05 | A failure before settlement redelivers with a higher delivery count |
| CK-T06 | An ordered subscription is refused or delivers in send order |

## Built adapters

| Adapter | Settlement | Ordering | Native dedupe | Delay | Dead letter | Size |
|---|---|---|---|---|---|---|
| [Service Bus](/guide/transports/azure-service-bus) | Per message | `MessageGroup` with session destinations, else none | Only with a configured window | Native | Native | 256 KiB option |
| [Storage Queues](/guide/transports/azure-storage-queues) | Per message | None | No | Up to 7 days | None; reject deletes | 49152 bytes (48 KiB) |
| [In-memory](/guide/transports/in-memory) | Per message | `SingleActiveConsumer` | No | None native; retry delays use the clock | Recorded in `Rejected` | 1 MiB option |

## Writing a new adapter

1. Map the broker to `SettlementModel` and `OrderingModel`.
2. Implement `ITransportSender` with the broker's batch API and the prefix rule.
3. Implement `IReceiver` with bounded in-flight work, back-pressure and a draining `StopAsync`. Add `IFaultReportingReceiver` and `IBacklogReportingReceiver` if the broker allows; only the Storage Queues receiver implements them today.
4. Implement `IReceivedMessage`; override `SettleAsync` when the broker can store a description and properties.
5. Declare `TransportCapabilities` honestly. Implement `ITransportTopology` when a destination maps to an entity with another name, or a receiver sends to an entity.
6. Add a `UseXxx` extension on `SinewMessagingBuilder` that registers the transport and `ITransport`.
7. Derive from `TransportConformanceTests` and run it on `net10.0` and `net11.0` against a fake client, an emulator or the in-memory broker, as the built adapters do.

## Open questions

- Whether the host should mark routes ordered from contracts (see ADR M12).
- Whether `TransportCapabilities` needs a batch byte limit.
- Which of Kafka and the other clouds are built, and in what order. RabbitMQ is built.
