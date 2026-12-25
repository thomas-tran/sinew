---
title: "M20: Azure Event Hubs transport"
description: Decision on how a log with positions meets a contract that settles one message at a time, and where retries, checkpoints and rejected events go.
type: design
area: transports
verified: develop e9aa58c
---

# M20: Azure Event Hubs transport

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the Azure Event Hubs emulator 2.2.1, Azurite and fakes. Not verified: a real namespace, Entra ID sign-in, throughput.
:::

**Status:** Proposed by the implementer on 2026-12-25 and implemented; not reviewed by the product owner · **Roadmap:** section 3, new adapters and stores · **Scope:** `src/Transports/Sinew.Transport.AzureEventHubs`

## Context

The [transport contract](/design/transport-spi) settles one message at a time: complete, retry later or reject. Event Hubs has no such call. A consumer group has one position in each partition, and everything before it counts as handled.

## Decisions

### 1. The transport maps settlement to positions, the consumer host does not change

Each partition has a pump that holds the events that are not settled. The position it saves is the one before the oldest of them, so a checkpoint never passes an event that was not handled. The [earlier design](/design/consumer-host) planned a partition-aware interface in the consumer host. It is not needed for correctness, and it would be public API for one adapter.

### 2. A retry waits in memory

| Option | For | Against |
|---|---|---|
| **A. Hold the event and deliver it again (chosen)** | No other entity. Order can be kept | The delivery count is lost at a restart. A long delay holds the position back |
| B. Publish it again to the event hub | A long delay blocks nothing | Every consumer group gets the copy |
| C. A retry event hub for each consumer | The count survives | More entities to create and grant, and order is lost |

`MaxUnsettledEvents` bounds A: when it is reached, the partition waits for its oldest event.

### 3. A rejected event is skipped, and the quarantine keeps it

Event Hubs has no dead-letter queue, and the transport declares that. It logs the rejection. The event itself stays until its retention ends.

### 4. An unreadable event is skipped, never thrown

Everyone with the sender role can write an event that has no byte body. An exception would stop the partition at the same event for good. It is logged, counted and passed.

### 5. Positions are saved on a timer

A checkpoint is a write to Blob Storage. One for each event would cost more than the event. A stop drains the handlers, saves the positions and only then gives the partitions up, so an ordinary deployment repeats little.

### 6. The SDK's processor base class, with its blob checkpoint store

`EventProcessorClient` hands over one event at a time and saves the position you give it, which fits decision 1 badly. The transport derives from `PluggableCheckpointStoreEventProcessor` in `Azure.Messaging.EventHubs` and uses the blob store of `Azure.Messaging.EventHubs.Processor`. Both are MIT licensed. Load balancing and ownership are the SDK's.

### 7. One consumer group for each consumer, and it must exist

Two consumers in one group would split its partitions, and each would lose events without an error. The transport refuses that within one process. It cannot see another service that uses the same group.

### 8. A receive waits 5 seconds, and nothing else opens the consumer group

After a receive fails with an error that can be retried, `AmqpConsumer` in version 5.12.2 of the SDK waits for the rest of its receive time before it opens a new link. The default time is 60 seconds, so a lost connection stopped every partition for up to a minute. The transport sets `MaximumWaitTime` to 5 seconds. It is not an option: a longer wait only makes the pause longer.

The transport also does not open the consumer group itself to find out whether it exists. A second reader on a partition that was moving to this instance delayed the move by 5 seconds on the emulator. The SDK checks the group when the receiver starts, and the transport turns that error into `EventHubsTopologyException`. A group that is mapped but has no subscription in the process is therefore not checked.

## Consequences

- New package `Sinew.Transport.AzureEventHubs`, the counter `sinew.consumer.unreadable` and log events 600 to 607.
- `SettlementModel.Offset` is implemented for the first time.
- Not claimed: Native AOT.

## Related

- [Azure Event Hubs](/guide/transports/azure-event-hubs)
- [Transport SPI](/design/transport-spi)
- [M12: Azure Service Bus and Functions](/adr/M12-azure-service-bus-and-functions)
