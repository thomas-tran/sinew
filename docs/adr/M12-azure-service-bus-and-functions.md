---
title: "M12: Azure Service Bus transport, existing-topology mode and the Azure Functions trigger adapter"
description: Decision on the Azure Service Bus transport, existing-topology mode and the Azure Functions trigger adapter.
type: design
area: transports
verified: 0e051d9
---

# M12: Azure Service Bus transport, existing-topology mode and the Azure Functions trigger adapter

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a fake client and the Service Bus emulator 2.0.1. Not verified: a real Service Bus namespace, Entra ID, a real Functions host. Not built: claim check, topic filters, batch and session Functions triggers.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. Verified against a fake client only; the emulator run is the open verification item · **Roadmap:** item 1.8 in `docs/engineering/roadmap.md` (SG-06, SG-07) · **Scope:** `src/Transports/Sinew.Transport.AzureServiceBus`, `src/Transports/Sinew.Transport.AzureFunctions`, `SubscriptionSinks` in `Sinew.Messaging`, tests under `tests/Sinew.Transport.AzureServiceBus.Tests` and `tests/Sinew.Transport.AzureFunctions.Tests`

## Context

Service Bus is the Azure broker with topics, native duplicate detection, dead-lettering and sessions. Two adopter needs sit on top of the transport itself:

- **SG-06.** The namespace is owned by a platform team and managed as code. The application must create nothing, and must say at startup which queue, topic or subscription is missing, not fail on the first message.
- **SG-07.** Services run as Azure Functions in the isolated worker. The Functions host owns the receiver and its lock renewal; the service must run the Sinew consumer pipeline for the message the trigger hands over, and settle it through `ServiceBusMessageActions`, without a second receiver.

The invariant of the existing adapters applies here too: **the adapter never claims more than the service does, and a configuration that needs more fails when the sender or receiver is created.**

## Decisions

### 1. Client library and authentication

`Azure.Messaging.ServiceBus` (Microsoft, MIT) and `Azure.Identity`. The public registration `UseAzureServiceBus(namespace, credential)` takes a host name and a `TokenCredential`, defaulting to `DefaultAzureCredential`. It refuses anything that looks like a connection string. There is one connection-string entry point, `UseAzureServiceBusEmulator`, which refuses a string without `UseDevelopmentEmulator=true`, so a shared access key for a real namespace cannot be configured through it.

Alternatives rejected: accepting any connection string (secrets in configuration); a custom AMQP client (large, and no advantage).

### 2. Topology: three modes, `Existing` by default

| Mode | Management calls | Behaviour |
|---|---|---|
| `Existing` (default) | Read | Creates nothing. At host start (a hosted service) and again when a sender or receiver is created, each configured queue, topic and subscription is read. A missing one fails with `ServiceBusTopologyException`, which names the entity and says nothing was created. Settings that would break the transport fail the same way: session flag mismatch, duplicate detection off or with a window shorter than configured, lock duration shorter than twice the renew interval. |
| `CreateMissing` | Read, create | Creates only what is missing, with the settings in the options; tolerates a concurrent creator. Existing entities are checked, never changed. Explicit opt-in. |
| `ExistingUnchecked` | None | For an identity without the management right. A missing entity shows at the first send or receive. |

Options considered: only `Existing` (rejected: a development namespace then needs a script, and the sample cannot run alone); only `CreateMissing` (rejected: contradicts SG-06); a separate `ITopologyProvisioner` SPI (rejected for now: no other transport needs it, and the transport SPI has no provisioning member). Checks are cached per entity and role, and a failed check is not cached, so the next attempt after someone creates the entity succeeds.

Management calls need `Azure Service Bus Data Owner` or a custom role with the management actions. This is why `ExistingUnchecked` exists. Which exception type the real service raises for 401 or 403 on the management call was not observed; every non-cancellation failure of a management call is reported as a topology failure with advice to grant the role or use `ExistingUnchecked`.

### 3. Mapping to the SPI

| SPI | Service Bus |
|---|---|
| `OutgoingEnvelope.MessageId` | `MessageId`. Native duplicate detection applies when the entity has it on |
| `Headers` | Application properties, text. Names starting `sinew.` are reserved and refused on send |
| `OrderingKey` | `SessionId`, only for a destination mapped `requiresSession` (see 4) |
| `DeliverAt` | `ScheduledEnqueueTime` when in the future |
| `Reject` with description and properties | `DeadLetterMessageAsync(reason, description, properties)`, so the dead-letter record carries what tier 1.7 settlement details carry |
| `RetryLater` | Abandon, see 5 |
| `RenewLease` and handler renewal | `RenewMessageLockAsync`, or the session lock for sessions |
| Delivery count | The service's count plus deliveries before a retry copy |
| Batch send | `ServiceBusMessageBatch`; a batch larger than one Service Bus batch is split in order; failures follow the prefix rule (`SendBatchException`) |

No time to live is set, as for Storage Queues: a default expiry would delete messages silently during an outage.

### 4. Sessions for ordering, driven by configuration

The SPI can carry an ordering key (`OutgoingEnvelope.OrderingKey`) and `Ordered` on routes and subscriptions, but **the consumer host never sets `Ordered` today**, so a transport cannot learn from the host that a destination needs sessions. Decision: sessions are configured per destination (`Queue(name, requiresSession: true)`). The transport then uses the ordering key as session ID, serves a session with one handler at a time, and declares `MessageGroup` ordering and per-key ordering across consumers only when at least one destination has sessions. A route or subscription that asks for ordering on a destination without sessions fails at creation, naming the `requiresSession` option. A destination with sessions and a message with no ordering key fails that message with the prefix rule.

Alternative rejected: using sessions for every ordered contract automatically. It needs the host to mark routes ordered (listed in "Not built" of M7 and still open) and needs entities created with sessions, which cannot be changed later.

Consequence: session-enabled entities cannot be mixed with non-session consumers. A session receiver replaces message locks with a session lock, so `RenewMessageLockAsync` is not used there.

### 5. Retry delay: Service Bus abandon has no delay

The service redelivers an abandoned message at once. The consumer's failure policy asks for delays. Options:

| # | Option | Verdict |
|---|---|---|
| A | Abandon always, drop the delay | Rejected: a poison message spins at full speed until the max delivery count. |
| B | Hold the message with its lock renewed for the delay, then abandon | **Used** for sessions and subscriptions, where a copy would change order or reach other subscriptions' queues (a subscription cannot be sent to individually). Bounded by `MaxLockRenewal`; a longer delay is refused. It occupies a `MaxInFlight` slot. |
| C | Send a scheduled copy with a new message ID, complete the original | **Used** for non-session queues. New ID because duplicate detection drops a repeat of the old one even after completion. The copy records the origin ID and prior deliveries so the envelope keeps one identity and the delivery count keeps growing. Scheduling happens first, so a crash in between duplicates (the inbox absorbs it) and never loses. |

C changes the native message ID the host sees on a queue only through `sinew.origin-message-id`, which the receiver maps back.

### 6. Capabilities declared

Settlement per message; native deduplication with the configured window (`null` means off, and a sender check requires it on the entity when configured); native delayed delivery; native dead-letter; lease renewal; `MaxMessageBytes` from an option (256 KiB default, the Standard tier; Premium allows more, and the transport does not detect the tier); no broker-side filtering (topic filters are not exposed; each subscription receives all messages of its topic).

### 7. Package for the Functions adapter: `Sinew.Transport.AzureFunctions`

Name kept parallel to the other transport packages. It is not a transport (it creates no receiver), but its only job is to settle Service Bus messages, and it shares the message mapping with `Sinew.Transport.AzureServiceBus` through internals made visible to it. Alternatives: a class inside the transport package (rejected: it would force the Functions worker extension package onto every Service Bus user); a generic "Functions" package for several triggers (rejected: nothing else exists to design against).

### 8. Functions adapter behaviour

- `ServiceBusTriggerAdapter.HandleAsync(consumer, message, actions, ct)` runs the sink of the named subscription once and settles through the actions. `SubscriptionSinks` (new, in `Sinew.Messaging`) returns the same `MessageConsumer` a receiver would have been given, so the pipeline is identical. A second overload takes any `IMessageSink`.
- The host's receivers must be off: `UseHost(h => h.RunReceivers = false)`. The relay may still run in the worker, or elsewhere.
- Auto-complete must be off. The adapter cannot detect the setting; the guide says so.
- Complete, dead-letter with reason, description and properties, abandon. A retry **delay is not honoured**: a trigger invocation has no way to schedule a copy, so `RetryLater` abandons at once and the service's max delivery count is the backstop. Pair it with a failure policy that does not rely on delays (`FailurePolicies.BrokerManaged`) or accept the fast retries.
- A lost lock when settling is counted (`sinew.consumer.lease.lost`) and logged, not thrown. Any other settlement failure fails the invocation.
- A cancelled invocation settles nothing; the lock runs out and the message returns.
- `Deferred` is refused: the invocation ends with the call.
- Lock renewal while the function runs is the host's (`maxAutoLockRenewalDuration` in host.json); the adapter only exposes `RenewLeaseAsync` for hooks.
- Session-enabled triggers (`ServiceBusSessionMessageActions`) are not accepted.
- Native AOT is not claimed; `IsAotCompatible=false` on both packages.

## Consequences

- A new dependency set: `Azure.Messaging.ServiceBus` 7.20.1, `Azure.Identity` (already used by Key Vault), `Microsoft.Azure.Functions.Worker.Extensions.ServiceBus` 5.24.0. All Microsoft, MIT. 7.21.0 of the client exists; 7.20.1 was pinned because it is the version that was restored and tested here. Raised to 7.21.0 on 2026-12-31: that client throws `ObjectDisposedException` on a session receiver it closed because the lock ran out or the link dropped, so the receiver counts that as a lost lock too.
- `Sinew.Messaging` gains one public type, `SubscriptionSinks`.
- Sessions are unreachable through the host until it marks routes ordered.

## Verification status (2026-12-07)

| Item | Status |
|---|---|
| Transport conformance kit (`TransportConformanceTests`) | Passes against a **fake client seam**: subclasses of the SDK types over an in-process broker written from the service documentation. |
| Service Bus emulator | **Run (2026-12-07), emulator 2.0.1 with SQL Server 2022 in containers, opt-in** (`SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y`, nightly workflow `emulator.yml`, not in the default build). Ran: the conformance kit CK-T01 to T06 in `CreateMissing` mode; the existing-topology checks through the management endpoint (port 5300); duplicate detection, dead-letter reason, description and properties, maximum delivery count, scheduling, delayed retry on a queue and on a subscription, lock renewal, sessions and order, the size limit; and the Interop filter-routing scenario against real SQL and correlation rules. Found and fixed: a rejected management setting (HTTP 400, raised as `ArgumentException`) was reported as a missing Data Owner role, and the fake differed on three points (batch on a missing entity, receiver kind on session entities, dead-letter description). Emulator limits that differ from the service: duplicate window at most 5 minutes, 50 queues and 50 topics, delete of a missing entity answers 400. **Not exercised:** `UseAzureServiceBusEmulator` registration itself, Entra ID, 401 and 403 exceptions, and `CancelScheduledMessageAsync`, which did not cancel in the emulator in one probe. The emulator is not the service. See the guide page. |
| Real namespace | **Not run.** No Entra ID authentication, no throughput, latency or cost figure, no check of the service's behaviour for the cases the emulator runs (duplicate window, session lock expiry, scheduled copies, abandon redelivery): those are verified against the emulator only. |
| Functions | Unit-tested against a fake `ServiceBusMessageActions`. Not run in a Functions host. |
| Native AOT | Not claimed. |

## Open questions

- Should the host mark routes and subscriptions `Ordered` from contracts, so sessions follow from the contract and not from a transport option?
- Should the retry copy path be offered for subscriptions through a per-subscription option once the cost of the hold is measured?
- A per-instance broadcast mode (Service Bus has no native one) is not built.

## Risks accepted and how each is mitigated

Accepted on 2026-12-07. The largest risk is that the transport has only run against a fake client.

| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| The transport has run against the emulator (2026-12-07) but never against a real namespace | The conformance kit (CK-T01 to T05) holds the fake to the same contract as the other transports. The product owner accepted the emulator licence terms on 2026-12-07, so a later step runs the kit against the emulator in a container, gated by an environment variable. The 1.0 notes say which broker behaviour was only emulated | The emulator differs from the service in places. A real-namespace run needs an Azure subscription, so it stays an open gate until the owner supplies one |
| Existing-topology verification needs the Data Owner role | `ExistingUnchecked` skips the management calls for identities without it, and the failure message names the option. The default stays `Existing`, so a missing entity fails at startup with its name rather than at the first send | In `ExistingUnchecked` a missing entity shows up at first use |
| A Functions trigger cannot delay retries, so a poison message retries fast until the service's maximum delivery count | The service's own maximum delivery count dead-letters it. The guide says to set it low for triggers and to use the host retry policy for pacing. The adapter abandons at once rather than pretending to delay | Fast retries burn attempts. This is a limit of the trigger model |
| The Functions adapter never ran in a real host, and auto-complete cannot be detected | The adapter takes the message and actions from the trigger and creates no receiver, so the behaviour at stake is settlement through the actions. The guide states that auto-complete must be off. The emulator step covers the settlement path | A host with auto-complete on can complete before the adapter settles. A host test belongs to the emulator step |
| The message size limit is an option, not detected, and no claim check exists | An oversize message is refused at staging with the limit in the error, never truncated, so it cannot corrupt silently. The limit defaults to the standard tier | An oversize outbox row stays stuck until the payload shrinks. The claim-check store is planned after 1.0 |
| A delayed-retry scheduled copy can duplicate a message after a crash | The inbox dedupe absorbs the duplicate, which is the framework's standing answer to at-least-once delivery | Handlers that declare `HandlerIsIdempotent` must be idempotent |
| The host never marks routes ordered, so sessions need destination mapping | Ordering without a session destination fails at sender or receiver creation and names the option, so it cannot be lost silently | Contract-driven ordering is a follow-up |
