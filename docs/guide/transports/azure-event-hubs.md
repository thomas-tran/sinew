---
title: Azure Event Hubs
description: Send and receive through Azure Event Hubs, a log with partitions, and know what differs from a queue before you choose it.
type: guide
area: transports
verified: develop e9aa58c
---

# Azure Event Hubs

::: info Status
Built. New after 1.0.0, not on NuGet yet. Tested on .NET 10 and .NET 11. Verified against: the Azure Event Hubs emulator 2.2.1 and Azurite in Docker, and fakes. Not verified: a real namespace or storage account, Entra ID sign-in and its roles, throughput, many partitions or instances. Decision record: [ADR M20](/adr/M20-azure-event-hubs-transport).
:::

`Sinew.Transport.AzureEventHubs` sends and receives through Azure Event Hubs. An event hub is a log, not a queue. Events stay for a set time, and each consumer group keeps its own position in every partition.

Use it for a stream that several services read at their own pace. For commands, dead-lettering or long delays use [Azure Service Bus](/guide/transports/azure-service-bus).

| What differs from a queue | Effect |
|---|---|
| A partition has one position, not a lock for each event | After a crash, or when a partition moves to another instance, events after the last saved position are delivered again. The [inbox](/guide/messaging/consumer-and-inbox) absorbs that |
| No dead-letter queue | A rejected event is logged and skipped. Turn on the [quarantine](/guide/durability/quarantine) to keep it |
| Retries wait in the memory of the process | The delivery count starts at 1 again after a restart |
| No delayed delivery, topic filters or broadcast | A configuration that asks for them is refused |

## Prerequisites

- `Sinew.Messaging`, `Sinew.Transport.AzureEventHubs` and a [store](/guide/stores/).
- The event hubs, and a consumer group for each consumer. Sinew creates neither.
- To receive: a blob container for the positions, with public access off. Several consumers can share it.

| Service | Role | On |
|---|---|---|
| Sends | Azure Event Hubs Data Sender | The event hub |
| Receives | Azure Event Hubs Data Receiver | The event hub |
| Receives | Storage Blob Data Contributor | The container |

## Steps

### 1. Register the transport

<<< @/../tests/Sinew.Transport.AzureEventHubs.Tests/DocSamples/EventHubsSamples.cs#register-event-hubs{csharp}

Leave the credential out to use `DefaultAzureCredential`. Pass `null` for the container in a service that only sends. A connection string or a shared access signature is refused, and the error does not repeat it.

A destination is the event hub of the same name, and a consumer reads through the consumer group of the same name. `Hub` and `ConsumerGroup` map other names and have them checked when the host starts. Two consumers cannot use one group: they would share its partitions, and each would miss events.

### 2. Keep the order you need

The ordering key becomes the partition key, with the tenant in front. Events with one key go to one partition. Set `OrderedByKey` on the subscription to keep their order through retries as well: an event that waits for a retry then holds back later events with its key.

### 3. Run it against the emulator

<<< @/../tests/Sinew.Transport.AzureEventHubs.Tests/DocSamples/EventHubsSamples.cs#emulator{csharp}

Event hubs and consumer groups come from the configuration file of the emulator. Microsoft asks you to accept its licence terms before you run it.

## Expected result

The relay sends the event, each consumer group handles it once per delivery, and the container holds one checkpoint blob for each partition with progress.

## Configuration

| `AzureEventHubsOptions` | Default | Effect |
|---|---|---|
| `StartFrom` | `Earliest` | Where a new consumer group starts: the oldest event that is kept, or only new ones |
| `CheckpointInterval` | 5 seconds | How often positions are saved. Shorter repeats fewer events and costs more writes |
| `MaxUnsettledEvents` | 256 | The most unsettled events held for each partition. It bounds what a crash repeats, and the largest batch |
| `HandlerFailureDelay` | 1 second | The wait after a handler threw before settling |
| `MaxMessageBytes` | 1 MiB | The largest event. Set 256 KiB on the Basic tier |
| `PrefetchCount` | 300 | Events fetched ahead for each partition. Lower it for large events, they are held in memory |
| `LoadBalancingInterval` | 30 seconds | How often an instance looks for partitions to take over |
| `PartitionOwnershipExpiration` | 2 minutes | How long a crashed instance keeps its partitions. At least twice the interval above |
| `CreateCheckpointContainer` | `false` | Creates the container. For development |

## Behaviour under failure

| Failure | What the framework does | What you see | What you do |
|---|---|---|---|
| A handler fails | The event is retried in this process. Its partition's position stays behind it | The retry metrics of the [consumer](/guide/messaging/consumer-lifecycle) | Fix the handler |
| One event keeps failing | Later events proceed until `MaxUnsettledEvents` are held. Then the partition waits | `sinew.consumer.backlog` rises | Limit the attempts and turn on the quarantine |
| An event is rejected | It is skipped | Log event 604, and the quarantine record if it is on. Without a quarantine, event 326 warns at the start | Replay it from the quarantine |
| An event is not a message at all | It is skipped before the consumer sees it | Log event 605, `sinew.consumer.unreadable` | Find out who publishes to the event hub |
| An instance crashes | Another one takes its partitions when the ownership expires, and handles events again from the saved position | Duplicates in `sinew.duplicates` | Nothing |
| A partition moves while a handler runs | The handler is cancelled | Log event 601, `sinew.consumer.lease.lost` | Nothing |
| A position cannot be saved | Delivery goes on. The next interval tries again | Log event 602 | Restore the storage account |
| An event hub, a group or a role is missing | At start: `EventHubsTopologyException`. Later: the receiver stops and the host replaces it | Log event 606, the health check | Create it, or grant the role |

## Security considerations

- Everyone with the sender role can write any event. Treat headers as untrusted, as with every transport ([threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md)).
- An event stays readable until its retention ends, also after it was handled or rejected. [Encrypt](/guide/security/encryption) contracts that hold personal data.
- Someone who can write to the checkpoint container can move a consumer forward, and it then misses events. Give the container to these services only.
- Log lines show an identifier from the sender only when it is short printable ASCII.

## Limits

- An event above the limit blocks its outbox shard, as on every transport. Register a [claim check](/guide/durability/claim-check).
- Headers that start with `sinew.` are reserved: refused on send and dropped on receipt.
- In three of about 145 test runs, the emulator stopped delivering one partition for at least 30 seconds. The cause is not proven, and it is not known whether the real service can do it. Alert on `sinew.consumer.backlog`, which each instance reports for its own partitions.
- The number of partitions limits how many instances of one consumer get work.
- Event Hubs Capture, the schema registry and the Kafka endpoint are not used.

## Related

- [Transports](/guide/transports/)
- [Ordered processing](/guide/messaging/ordered-processing)
- [Azure](/guide/cloud/azure)
- [Metrics](/reference/metrics)
