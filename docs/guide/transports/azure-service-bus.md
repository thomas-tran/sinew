---
title: Azure Service Bus transport
description: Use Service Bus queues, topics and sessions as a Sinew transport, with existing-topology mode and the emulator results.
type: guide
area: transports
verified: af13b92
---

# Azure Service Bus

The Azure Service Bus adapter carries messages on queues and topics with subscriptions. It uses the service's native duplicate detection, dead-letter queue and scheduled delivery, and sessions for per-key order. It signs in with Microsoft Entra ID only.

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against a fake client, and run against the Azure Service Bus **emulator** (2.0.1) in a container: the conformance kit, the topology checks, sessions, dead-lettering, scheduling, lock renewal and subscription rules. **Not run against a real namespace.** The emulator is Microsoft's local stand-in, not the service, and differs from it in places (see [The emulator](#the-emulator)). No throughput, latency or cost figure exists. The package is `Sinew.Transport.AzureServiceBus`. The decisions and what is not verified are in [ADR M12](/adr/M12-azure-service-bus-and-functions) (status: Accepted on 2026-12-07). To run handlers as Azure Functions, see [Azure Functions trigger](/guide/transports/azure-functions).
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

`UseAzureServiceBus` takes the namespace host name, never a connection string, and signs in with `DefaultAzureCredential` unless you pass a credential. That is the managed identity in Azure and your own account on a workstation. The identity needs **Azure Service Bus Data Sender** and **Azure Service Bus Data Receiver** on the entities, and **Azure Service Bus Data Owner** for the management calls described below. [`sinew topology`](/guide/diagnostics#topology) lists which identity sends to and receives from which entity: `send` is the Data Sender role and `receive` the Data Receiver role on that entity.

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
| `LockDuration` | 1 minute | The lock duration of entities created in `CreateMissing` mode, 5 seconds to 5 minutes, and at least twice `LockRenewInterval`. An existing entity's lock is checked against `LockRenewInterval`, not against this option |
| `LockRenewInterval` | 20 seconds | How often the lock is renewed while a handler runs. The lock must last at least twice this |
| `MaxLockRenewal` | 30 minutes | The longest a message is held. After that the handler is cancelled and the message returns. Also the longest retry delay held on a subscription or session |
| `MaxDeliveryCount` | 10 | The delivery count after which Service Bus dead-letters a message, for entities created in `CreateMissing` mode; at least 1 |
| `DuplicateDetectionWindow` | none | 20 seconds to 7 days. When set, entities must have duplicate detection on with at least this window, and the transport declares native deduplication |
| `MaxMessageBytes` | 256 KiB | The size the transport declares; the SDK enforces the real limit when batching |
| `PrefetchCount` | 0 | Passed to the receiver. Prefetched messages hold their lock, so keep it low |
| `ReceiveWait` | 5 seconds | How long one receive call waits |
| `SessionIdleTimeout` | 5 seconds | How long a session waits for its next message |
| `MinFailureBackoff`, `MaxFailureBackoff` | 500 ms, 30 seconds | Backoff after a failed receive |

## What the adapter does

- **Send.** A batch is built with the SDK's batch, which knows the service's size limit, and split when it does not fit. A failure leaves the earlier batches sent and reports the first message of the failed batch and all later ones as `SendBatchException`. A message that cannot fit alone fails with its size; **an outbox row that can never fit blocks its shard.** Register a [claim check](/guide/durability/claim-check) store if payloads can grow that large. A timeout may leave a batch accepted in whole or part. The entity's duplicate detection and the consumer's inbox absorb the resend.
- **Headers.** Envelope headers travel as application properties, as text. A header name that starts with `sinew.` is refused on send: those names are the transport's own.
- **Scheduling.** A delivery time in the future becomes the scheduled enqueue time. No time to live is set.
- **Receive.** At most `MaxInFlight` messages are handled at once, and the adapter fetches only as many as there are free slots. While a handler runs the lock is renewed. If renewal fails because the lock is gone, the handler's token is cancelled and `sinew.consumer.lease.lost` is counted.
- **Reject.** The message is dead-lettered with the reason, the description and the properties the settlement decision carries. A message whose AMQP body is not binary data, which Sinew never sends, is dead-lettered as `InvalidEnvelope` without reaching the consumer.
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

The Service Bus emulator has no Microsoft Entra ID, so `UseAzureServiceBusEmulator(connectionString)` exists for it. It accepts only a connection string that contains `UseDevelopmentEmulator=true`, so a real namespace's key cannot be configured through it. The method takes a second connection string for the emulator's management endpoint (port 5300). The emulator tests build the transport directly over the SDK clients, so **the `UseAzureServiceBusEmulator` registration itself has not been exercised against the emulator.**

### Running the tests locally

The tests need Docker and are off unless you accept the licence terms of the two images they start, `mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1` and `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04` (the emulator keeps its state in SQL Server). Without the variable nothing is pulled or started, and the tests are skipped. The same happens when Docker is not running or the containers do not start.

```bash
SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y dotnet test --project tests/Sinew.Transport.AzureServiceBus.Tests -c Release -f net10.0 --filter-namespace "*Tests.Emulator"
SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y dotnet test --project tests/Sinew.Interop.Tests -c Release -f net10.0 --filter-class "*EmulatorFilterRoutingTests"
```

The first run pulls the images and takes several minutes; the transport suite then takes about four. The emulator reads its entities from a generated `Config.json` only at start, so the tests create their entities through the management API and delete them afterwards: the emulator holds at most 50 queues and 50 topics. Run them per project, as above: `dotnet test --solution` with the variable set starts one emulator and one SQL Server for each test project and target framework at once, and on a 15 GB Docker Desktop two Interop cases timed out on management calls in that run (they passed alone on `net11.0`). They are not in the default CI build. A nightly and on-demand workflow, `emulator.yml`, runs them on an Ubuntu runner; it has not been run there often enough to call reliable.

### What ran against the emulator

- The conformance kit, CK-T01 to CK-T06, in `CreateMissing` mode.
- `Existing` mode against provisioned queues, session queues, topics and subscriptions: a missing entity is named and nothing is created; sessions, duplicate detection and lock settings that do not match are refused; `CreateMissing` is idempotent and two creators at once both succeed; `ExistingUnchecked` fails at the first send.
- Native duplicate detection on a queue and a topic, including a resend after completion and after the window.
- Reject to the dead-letter queue with reason, description and properties; dead-lettering at the maximum delivery count.
- Scheduled delivery, delayed retry on a queue (scheduled copy) and on a subscription (lock hold), and lock renewal past the lock duration.
- Sessions: order per key across several keys, a retry that returns the same message first, a delayed retry that holds the session, and session lock renewal.
- The message size limit and batch splitting.
- The Interop filter-routing scenario against real subscription rules: SQL filters (equality, `LIKE`, `IN`, `EXISTS`, `NOT`, combinations with the business key and `sys.Label`) and correlation filters, over what the transport and the plain profile write. The test-only `SqlFilterPredicate` agrees with the emulator on every case in the comparison theory.

### Where the emulator differs from the fake, and from the service

| Behaviour | Fake before | Emulator | Now |
|---|---|---|---|
| Opening a batch for a missing entity | No error | `ServiceBusException`, `MessagingEntityNotFound` | Fake fixed; `ExistingUnchecked` shows this at the first send |
| A plain receiver on a session entity, or a session receiver on a plain one | Accepted | `InvalidOperationException` | Fake fixed |
| Description of a dead letter at the maximum delivery count | No service-style description | Reason `MaxDeliveryCountExceeded` with the service's description | Fake fixed |
| A resend after completion inside the duplicate window | Dropped | Dropped | Fake already agreed; a test pins it |
| Largest message | 256 KiB including headers | Same: 255 KiB accepted, 256 KiB refused | Fake already agreed; a test pins it |
| A management setting the service refuses | Not modelled | HTTP 400, raised by the SDK as `ArgumentException` (not `ServiceBusException`) | The adapter named the Data Owner role for this. **Fixed**: it now names the setting |
| Duplicate detection window | Any | At most 5 minutes; the service accepts up to 7 days | Not changed. Set a window of 5 minutes or less for the emulator |
| Deleting an entity that does not exist | Entity not found | HTTP 400 (`ArgumentException`), where a read says entity not found | Test cleanup tolerates both |
| Number of entities | Unlimited | 50 queues and 50 topics, then HTTP 403 | Tests delete what they create |
| Subscription rule names and SQL property names | n/a | Matched case-insensitively; string values case-sensitively | `SqlFilterPredicate` matches names case-insensitively over received messages |
| `CancelScheduledMessageAsync` | n/a | Did not cancel the message in the one probe run | Not relied on by the adapter. Not investigated further |
| Accepting the next session when none has messages | n/a | Blocks for the SDK's try timeout, then `ServiceTimeout` | The adapter already treats it as "no session yet" |

A pass against the emulator says the adapter keeps its contract over the real client libraries and the emulator's broker. It does not say the service behaves the same. In particular, the real service's limits (duplicate window, entity counts, message size on Premium), its throttling and the exceptions for an identity without rights (401 and 403) were not observed.

## Troubleshooting

| Symptom or exact error text | Cause | Fix |
|---|---|---|
| `Service Bus queue 'payments' does not exist in namespace ... The transport is in Existing mode and creates nothing.` | The entity is missing and the mode is the default | Create it in your infrastructure code, or use `CreateMissing` on a development namespace |
| The topology check fails for an identity that can send and receive | Reading entity settings needs the management right | Grant `Azure Service Bus Data Owner` for the check, or use `ExistingUnchecked` |
| A send fails with the session or ordering key named | A session destination got a message with no ordering key, or a key over 128 characters | Set the ordering key on the contract |

## Not built

- Topic filters and rules, and per-instance broadcast.
- Detecting the namespace tier for `MaxMessageBytes`.
- Marking routes ordered from contracts, so that sessions follow from the contract.
- A run against a real namespace, Entra ID sign-in, throughput and cost figures, Native AOT.

## Related

- [Transports overview](/guide/transports/)
- [Azure Functions trigger](/guide/transports/azure-functions)
- [Azure Storage Queues](/guide/transports/azure-storage-queues)
- [Transport SPI design](/design/transport-spi)
- [ADR M12](/adr/M12-azure-service-bus-and-functions)
