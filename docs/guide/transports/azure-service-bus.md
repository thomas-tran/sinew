# Azure Service Bus

The Azure Service Bus adapter carries messages on queues and topics with subscriptions. It uses the service's native duplicate detection, dead-letter queue and scheduled delivery, and sessions for per-key order. It signs in with Microsoft Entra ID only.

::: info Status
Built and tested against a fake client, not against a real namespace or the Service Bus emulator. The fake is written from the service documentation and passes the transport conformance kit; it can differ from the service. No throughput, latency or cost figure exists. The package is `Sinew.Transport.AzureServiceBus`. The decisions and what is not verified are in [ADR M12](/adr/M12-azure-service-bus-and-functions) (status: Accepted on 2026-12-07). To run handlers as Azure Functions, see [Azure Functions trigger](/guide/transports/azure-functions).
:::

## Capabilities

| Capability | Azure Service Bus |
|---|---|
| Topics and fan-out | Yes. A topic with one subscription per consumer name |
| Ordering | Per session, only for destinations you map with `requiresSession` |
| Duplicate detection | Native, when the entity has it on; the transport checks it matches your window. The consumer's inbox stays the authority |
| Dead-letter queue | Native. A rejected message carries its reason, description and properties |
| Delayed delivery | Native scheduling |
| Lease renewal | Yes, message lock or session lock |
| Message size | 256 KiB by default (Standard tier). Premium allows more: set `MaxMessageBytes` yourself, the adapter does not detect the tier |
| Broker-side filtering | No. Each subscription receives every message of its topic |
| Consumer modes | Competing only. No per-instance broadcast |

## Register the transport

`UseAzureServiceBus` takes the namespace host name, never a connection string, and signs in with `DefaultAzureCredential` unless you pass a credential. That is the managed identity in Azure and your own account on a workstation. The identity needs **Azure Service Bus Data Sender** and **Azure Service Bus Data Receiver** on the entities, and **Azure Service Bus Data Owner** for the management calls described below.

A destination is a queue of the same name unless you map it. Map a topic and its subscriptions to receive events on several consumers.

<<< @/../samples/DocSamples/ServiceBus.cs#register-service-bus{csharp}

The messages are ordinary Sinew contracts:

<<< @/../samples/DocSamples/ServiceBus.cs#payment-contract{csharp}

Resolve `AzureServiceBusTransport` (also registered as `ITransport`) to subscribe, as for the other transports.

## Existing topology (the default)

The adapter creates nothing unless you ask. In the default mode, `Existing`, a hosted service reads every configured queue, topic and subscription when the host starts. A missing one stops the start with its name, and nothing is created.

<<< @/../samples/DocSamples/ServiceBus.cs#existing-topology{csharp}

The failure reads like this:

```text
Service Bus queue 'payments' does not exist in namespace 'contoso-prod.servicebus.windows.net'. The transport is in Existing mode and creates nothing. Create it, or set Topology to CreateMissing for an environment where the application may create entities.
```

The check also refuses settings that would break the transport: sessions on the entity that do not match your mapping, duplicate detection off (or a window shorter than the one you configured) when you configured one, and a lock duration shorter than twice `LockRenewInterval`. Each message names the entity and the option.

**The check needs the management API.** Reading an entity's settings needs `Azure Service Bus Data Owner`, or a custom role with the management actions. An identity that may only send and receive fails the check, and the error says so. Either grant the role for the check, or turn the check off:

<<< @/../samples/DocSamples/ServiceBus.cs#unchecked-topology{csharp}

In `ExistingUnchecked` no management call is made, and a missing entity shows at the first send or receive.

### Creating entities

`CreateMissing` creates what is missing with the settings you give, and checks what exists without changing it. It needs `Azure Service Bus Data Owner`. Use it for development namespaces. For production, create the entities in your infrastructure code, because settings such as sessions cannot be changed on an existing queue.

<<< @/../samples/DocSamples/ServiceBus.cs#create-missing{csharp}

## Ordering with sessions

Service Bus orders messages per session. Map a destination with `requiresSession: true`, and the message's ordering key becomes its session ID. A session is served by one handler at a time, so messages with one key are handled in the order they were sent, while different keys run in parallel up to `MaxInFlight`.

<<< @/../samples/DocSamples/ServiceBus.cs#sessions{csharp}

Rules:

- The queue must have been created with sessions. The check refuses a mismatch either way.
- A message sent to a session destination without an ordering key fails, with its index, as `SendBatchException`.
- A key is at most 128 characters, the service limit for session IDs.
- A route or subscription that asks for ordering on a destination without sessions fails when the sender or receiver is created, and names `requiresSession`.
- Today the consumer host does not mark routes ordered from contracts. Ordering comes from the mapping, and nothing else turns it on.
- A session that has no message for `SessionIdleTimeout` is released, so another session can be served.

## Options

| Option | Default | Meaning |
|---|---|---|
| `Topology` | `Existing` | `Existing`, `CreateMissing` or `ExistingUnchecked` |
| `LockDuration` | 1 minute | The lock the adapter expects (checked) or creates with |
| `LockRenewInterval` | 20 seconds | How often the lock is renewed while a handler runs. The lock must last at least twice this |
| `MaxLockRenewal` | 30 minutes | The longest a message is held. After that the handler is cancelled and the message returns. Also the longest retry delay held on a subscription or session |
| `MaxDeliveryCount` | 10 | Used when creating entities |
| `DuplicateDetectionWindow` | none | When set, entities must have duplicate detection on with at least this window, and the transport declares native deduplication |
| `MaxMessageBytes` | 256 KiB | The size the transport declares; the SDK enforces the real limit when batching |
| `PrefetchCount` | 0 | Passed to the receiver. Prefetched messages hold their lock, so keep it low |
| `ReceiveWait` | 5 seconds | How long one receive call waits |
| `SessionIdleTimeout` | 5 seconds | How long a session waits for its next message |
| `MinFailureBackoff`, `MaxFailureBackoff` | 500 ms, 30 seconds | Backoff after a failed receive |

## What the adapter does

- **Send.** A batch is built with the SDK's batch, which knows the service's size limit, and split when it does not fit. A failure leaves the earlier batches sent and reports the first message of the failed batch and all later ones as `SendBatchException`. A message that cannot fit alone fails with its size; claim check, the planned remedy, does not exist yet, so **an outbox row that can never fit blocks its shard.** A timeout may leave a batch accepted in whole or part. The entity's duplicate detection and the consumer's inbox absorb the resend.
- **Headers.** Envelope headers travel as application properties, as text. A header name that starts with `sinew.` is refused on send: those names are the transport's own.
- **Scheduling.** A delivery time in the future becomes the scheduled enqueue time. No time to live is set.
- **Receive.** At most `MaxInFlight` messages are handled at once, and the adapter fetches only as many as there are free slots. While a handler runs the lock is renewed. If renewal fails because the lock is gone, the handler's token is cancelled and `sinew.consumer.lease.lost` is counted.
- **Reject.** The message is dead-lettered with the reason, the description and the properties the settlement decision carries.
- **Retry with a delay.** The service has no delayed abandon. On a queue without sessions the adapter sends a scheduled copy under a new message ID and completes the original. The copy has a new ID because duplicate detection would drop a repeat of the old one even after completion. The consumer still sees the first message's ID, and its delivery count keeps growing. If the process dies between scheduling and completing, the message is delivered twice; the inbox absorbs it. On a subscription or a session the adapter keeps the message locked for the delay and then abandons it, because a copy cannot be sent to one subscription and would change order. **This occupies a `MaxInFlight` slot for the delay and is limited by `MaxLockRenewal`; a longer delay is refused.**
- **Retry without a delay** abandons at once.
- **Handler failure.** A sink that throws before settling has its message abandoned.
- **Stop.** Fetching stops, handlers get the drain time, then they are cancelled and unfinished messages are abandoned at once or left to their lock, as `DrainOptions` says.

## What fails at startup

- A namespace that looks like a connection string or URL.
- Topic templates and patterns, consumer modes other than competing, and ordering without a session destination.
- A handler timeout longer than `MaxLockRenewal`, `MaxInFlight` below 1, inconsistent options.
- A missing entity or a mismatched setting in `Existing` mode (host start), as above.

## The emulator

The Service Bus emulator has no Microsoft Entra ID, so `UseAzureServiceBusEmulator(connectionString)` exists for it. It accepts only a connection string that contains `UseDevelopmentEmulator=true`, so a real namespace's key cannot be configured through it. The emulator's documentation describes a management endpoint on a separate port for the administration client, so the method takes a second connection string for it. **The emulator was not run for this release**: its image is a download with its own licence terms, which were not accepted here, so neither the conformance kit nor the topology checks have run against it.

## Not built

- Claim check for oversize messages.
- Topic filters and rules, and per-instance broadcast.
- Detecting the namespace tier for `MaxMessageBytes`.
- Marking routes ordered from contracts, so that sessions follow from the contract.
- A run against the emulator or a real namespace, Entra ID sign-in, throughput and cost figures, Native AOT.
