---
title: Azure Storage Queues transport
description: Send and receive Sinew messages through Azure Storage Queues, with its limits stated.
type: guide
area: transports
verified: 5457b84
---

# Azure Storage Queues

The Azure Storage Queues adapter sends messages through a storage account queue. It is the cheap, simple Azure queue: there is no namespace to size and a message costs a few storage operations. It is also the least capable one. There are no topics, no ordering guarantee, no duplicate detection, no dead-letter queue, and a message holds 48 KiB. Sinew does not hide that: the adapter declares what it lacks, and configuration that asks for more fails when the sender or receiver is created.

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against Azurite, the Microsoft storage emulator. Not run against a real storage account, and no throughput or cost figure exists. The package is `Sinew.Transport.AzureStorageQueues`. The decisions and what is not verified are in [ADR M7](/adr/M7-azure-storage-queues). `UseHost()` starts the outbox relay and the receivers (the [Aspire shop sample](/guide/samples/aspire-shop) does); `OutboxRelay.RunAsync` is for a host you write yourself, as `StorageQueuesShop` does.
:::

Use it for background work where cost and simplicity matter and the limits above are acceptable. Use [Azure Service Bus](/guide/transports/azure-service-bus) when you need topics, per-key order, native duplicate detection or dead-lettering.

## Capabilities against Azure Service Bus

| Capability | Storage Queues | Service Bus |
|---|---|---|
| Topics and fan-out | No. Configuration that asks for topics fails at startup | Yes |
| Ordering | No guarantee. Ordered routes and subscriptions fail at startup | Per session |
| Duplicate detection | None. The consumer's inbox removes duplicates | Native window, plus the inbox |
| Dead-letter queue | None. A rejected message is deleted | Native |
| Message size | 48 KiB of headers and payload (64 KiB after Base64) | 256 KiB by default option; more on Premium |
| Delayed delivery | Up to 7 days (initial invisibility) | Native scheduling |
| Lease renewal | Yes, `UpdateMessage` every half visibility timeout | Yes, lock renewal |
| Delivery count | The service's dequeue count | The service's delivery count |
| Consumer modes | Competing consumers only | Competing, plus subscriptions |

## Send and receive

The sample is `samples/StorageQueuesShop`. A test runs it against Azurite, so the code below is code that works. It keeps the outbox in memory so that it needs only a storage account; a real service uses a durable store such as [PostgreSQL](/guide/stores/postgresql-message-store).

### Declare the message

The contract is a small record. Keep payloads well under the limit.

<<< @/../samples/StorageQueuesShop/Shop.cs#order-placed-contract{csharp}

### Register the transport

`UseAzureStorageQueues` takes a storage account connection string, or `UseDevelopmentStorage=true` for Azurite. The `shop-` prefix is added to every destination to form the queue name.

<<< @/../samples/StorageQueuesShop/Shop.cs#register-shop{csharp}

For managed identity, use the overload that takes a client factory. The factory must pass the client options it receives to the client, because they carry the Base64 message encoding the adapter relies on. Entra ID was not exercised in the tests.

### Stage, relay and consume

<<< @/../samples/StorageQueuesShop/Shop.cs#place-order{csharp}

The relay sends committed rows to the queue ([outbox and relay](/guide/messaging/outbox-and-relay)). The consumer handles them in one transaction with its inbox record ([consumer and inbox](/guide/messaging/consumer-and-inbox)).

<<< @/../samples/StorageQueuesShop/Shop.cs#inventory-consumer{csharp}

<<< @/../samples/StorageQueuesShop/Shop.cs#subscribe-inventory{csharp}

## Options

| Option | Default | Meaning |
|---|---|---|
| `VisibilityTimeout` | 30 seconds | How long a received message is invisible, and the lease the adapter renews. 1 second to 7 days |
| `MaxLeaseRenewal` | 30 minutes | The longest a lease is renewed. After that the handler is cancelled and the message becomes visible |
| `MinPollInterval`, `MaxPollInterval` | 100 ms, 2 seconds | Wait after an empty poll, doubling up to the maximum. Each poll is a billed storage transaction |
| `CreateQueuesIfMissing` | `true` | Create the queue when a sender or receiver is created. Turn it off when the identity may not create queues; a missing queue then fails at startup with its name |
| `QueueNamePrefix` | empty | Put in front of each destination to form the queue name |
| `QueueNames` | empty | Queue name per destination, for destinations that are not valid queue names. It overrides the prefix |
| `UndecodableMessageDelay` | 1 hour | How long a message that is not a Sinew message stays hidden |

The queue names follow the Storage rules: 3 to 63 characters, lower-case letters, digits and single hyphens, starting and ending with a letter or digit. A destination such as `payments.commands` is refused with the rule and the name; map it with `QueueNames`. Names are validated, never rewritten.

## What the adapter does

- **Send.** One message per request, in order. A failure at message `i` leaves the earlier ones sent and fails `i` and all later ones, which is what the relay expects. Messages never expire in the queue; the service default of 7 days is switched off.
- **Message size.** The envelope headers and the payload travel in one binary frame, Base64-encoded by the client. A frame of at most 49152 bytes fits the 64 KiB limit. A larger message fails with its size. **An outbox row that can never fit blocks its shard.** Register a [claim check](/guide/durability/claim-check) store if payloads can grow that large.
- **Delayed delivery.** A delivery time within 7 days becomes the initial invisibility, rounded up to whole seconds so a message never arrives early. A time beyond 7 days fails: keep long schedules in the Sinew store, which sends them when they are within reach.
- **Receive.** The adapter polls for at most as many messages as there are free `MaxInFlight` slots, so a leased message never waits for a handler. While a handler runs, the lease is renewed. If renewal is impossible (the message was deleted or cleared, or the lease ran out), the handler's token is cancelled and `sinew.consumer.lease.lost` is counted.
- **Delivery count.** The dequeue count of the service. `MessageConsumer` uses it for its retry delay and `MaxDeliveryAttempts`, so retries work as on any other transport.
- **Retry.** A retry sets the message invisible for the delay, rounded up to whole seconds.
- **Crash.** A message whose handler never settled becomes visible when its lease lapses, with a higher delivery count.
- **Reject.** The service has no dead-letter queue, so a rejected message is deleted and a warning is logged. The content is gone from the broker. A consumer with `QuarantineRejected` on keeps a copy in the message store's [quarantine](/guide/durability/quarantine) first.
- **A message that is not a Sinew message** is not delivered and not deleted. It is hidden for `UndecodableMessageDelay` and an error is logged every time it is seen.
- **Backlog.** The receiver reports the queue's approximate message count, which feeds `sinew.consumer.backlog`. The service's count includes leased messages and lags.
- **Stop.** Fetching stops, handlers get the drain time, and unfinished messages are made visible at once or left until their lease lapses, as `DrainOptions` says.

## What fails at startup

| Configuration | Result |
|---|---|
| An ordered route or subscription | `NotSupportedException`: use Service Bus sessions, or one queue per partition |
| A topic template or topic patterns | `NotSupportedException` |
| A consumer mode other than competing | `NotSupportedException` |
| A queue name that Storage does not accept | `ArgumentException` naming the rule |
| A visibility timeout outside 1 second to 7 days, or a renewal limit shorter than it | `ArgumentException` when the transport is created |
| A handler timeout longer than `MaxLeaseRenewal` | `InvalidOperationException` |

Two things are **not** refused at startup. The host never marks a sender route ordered, so a contract with an ordering key is sent with no order on this transport; only a subscription with `OrderedByKey` is refused, by the host at start and by the adapter. And a delivery time beyond 7 days is data, not configuration, so it fails when the message is sent; a host can check `Capabilities.MaxDelay` at startup.

## Testing

The tests start Azurite in a container with the Testcontainers package and the image `mcr.microsoft.com/azure-storage/azurite`, pinned to a tag. They need a running Docker daemon; skip them with `--filter-not-trait "Category=Integration"`. The transport conformance kit passes, and these cases are specific to this adapter:

| Case | Checked |
|---|---|
| A message at exactly the largest frame | Accepted by the emulator |
| One byte over | Refused with size and claim check; nothing enqueued |
| Oversize in the middle of a batch | Earlier messages sent, the rest reported failed |
| Delay | Not visible before its time, arrives after; exactly 7 days accepted; beyond refused |
| No expiry | The sent message expires far in the future |
| Redelivery after a stopped receiver | Back after the visibility timeout with delivery count 2 |
| Renewal | No other receiver gets the message while a handler outlasts the timeout |
| Lost lease | The handler's token is cancelled |
| Delivery count | 1, 2, 3 across retries |
| Competing receivers | Every message handled once |
| `MaxInFlight` | Peak concurrency equals the limit |
| Foreign message | Hidden, not deleted, not delivered |
| Queue creation and names | Idempotent; off means startup failure; invalid names refused |
| Unsupported configuration | Ordered, topics and consumer modes refused |
| Outbox relay and `MessageConsumer` | Delivery, retry by dequeue count, rejection at the limit, duplicate absorbed by the inbox |

Azurite is an emulator. It does not exercise the real service's throttling, limits or error codes.

## Limits

| Limit | Value |
|---|---|
| Message size | 49152 bytes of headers and payload (64 KiB after Base64) |
| Delay | 7 days |
| Visibility timeout | 1 second to 7 days, whole seconds |
| Messages per poll | 32 |
| Ordering, topics, duplicate detection, dead-letter | None |
| Throughput, latency, cost | Not measured |

## Related

- [Transports overview](/guide/transports/)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [ADR M7](/adr/M7-azure-storage-queues)
