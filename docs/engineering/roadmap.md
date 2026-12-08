# Roadmap and implementation plan

This page turns the gaps in the [feature-parity matrix](feature-parity.md) into ordered work. It states why each item sits where it does, what it depends on, how it is verified, and what is not promised. [Stages](stages.md) records what exists today; this page records what is next.

## How priority is decided

Four questions, asked in this order. An item moves up when the answer to an earlier question is yes.

1. **Does other work wait for it?** Dependencies decide order before anything else. Building batching before a consumer host exists would mean writing it twice.
2. **Does its absence stop someone adopting Sinew?** Compared with MediatR, Wolverine and the others, which missing item makes a team say "not yet"? Those come before features that only add polish.
3. **Can it lose or corrupt data, or weaken security?** Quarantine, idempotency and encryption protect production data. A missing convenience costs time; a missing safeguard costs an incident.
4. **What does it cost to build and keep correct?** Cheap items that unblock others go first. Expensive items that nobody has asked for yet are decisions, not commitments.

The delivery order set on 2026-12-06 still applies: the core first, then the Azure stack, then plans only for other clouds. Everything in Tier 0 to 3 below belongs to the core.

## Where things stand

The messaging pieces exist as libraries: envelope, in-memory transport, store interface, PostgreSQL store, outbox relay, inbox consumer, sagas. They are not yet connected to `IDispatcher`, nothing runs them on a schedule, and only an in-memory transport exists. Until Tier 0 is finished, Sinew is a good in-process dispatcher with a messaging toolkit beside it, not a messaging framework. The docs say so, and this plan fixes it first.

## Tier 0: make the messaging core a framework

Status of 0.4 and 0.5 (2026-12-06, merged): `IMessageScheduler` (schedule, cancel), recurring schedules, `IdempotentExecutor` receipts and `.WithIdempotency()` on `MapCommand` are built and tested on the in-memory and PostgreSQL stores. Not done: a hosted service to run the recurring loop and purge receipts (0.2), overlap, pause and time zones, a cancellation tombstone, `[Idempotent]`. See [stages](stages.md#scheduling-and-idempotency-roadmap-0-4-and-0-5) and [ADR M5](../adr/M5-scheduling-and-idempotency.md).

Status of 0.1 (2026-12-06): `PublishAsync` to the outbox, `[Message]` contracts, `AddSinewMessaging`, `UsePostgreSql` and the in-memory options are built and tested, with the sample and the crash tests. Not done from 0.1: generator-emitted contract registration, delivery to `IEventHandler<T>` of an integration event, and a hosted relay (the last two belong to 0.2). See [stages](stages.md#dispatcher-to-outbox-roadmap-0-1).

Status of 3.3 (2026-12-06): the EF Core store is built and passes the conformance kit on PostgreSQL and on SQL Server (LocalDB and, since 2026-12-07, the SQL Server 2022 Linux container in CI; Azure SQL is not verified). See [stages](stages.md#ef-core-store-roadmap-3-3) and [ADR M4](../adr/M4-efcore-store.md).

Nothing else in messaging can be called finished until these exist.

| # | Work item | Why here | Depends on | Done when |
|---|---|---|---|---|
| 0.1 | **Dispatcher to outbox.** `PublishAsync` stages integration events in the caller's transaction; `[Message]` routes; `AddSinew()` plus `UsePostgreSql()` registration | Every messaging competitor has this integrated. It is the reason to pick a messaging framework over a dispatcher | Stage 3 slice (done) | A sample publishes in a PostgreSQL transaction, the relay sends it, a consumer handles it, with a crash test between commit and send |
| 0.2 | **Consumer host** (built and merged, see [ADR M3](../adr/M3-consumer-host.md); saga subscriptions are not built; retention and receiver restart are built on `wt/retention`, see [ADR M14](../adr/M14-retention-and-receiver-supervision.md), Accepted). Hosted services that run the relay, consumers, saga purge and retention; start, stop and drain | Batching, partitioning, local queues and scheduling all run inside it | 0.1 | Graceful shutdown drains in-flight messages; a second host instance takes over leases |
| 0.3 | **Error policies, quarantine and replay** (built and merged, see [ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md): pluggable failure policy, opt-in store-backed quarantine and a replay service for the in-memory and PostgreSQL stores; **not built:** the CLI command, the circuit breaker, quarantine in the EF Core store, retention of resolved records, and parking a key behind a retried message). Retry, delay and discard rules per exception; poison messages stored, listed and replayable; circuit breaker | Data-loss risk. A claimed row with an unreadable envelope currently stops its shard. Wolverine, MassTransit, NServiceBus and CAP all offer operator replay | 0.2 | A poison message is parked, other messages on the shard continue, an operator replays it with a CLI command |
| 0.4 | **Scheduling API.** `ScheduleAsync`, cancel, recurring schedules | The store and saga timeouts already do the hard part, so exposing it is cheap | 0.2 | Scheduled and cancelled messages survive a restart |
| 0.5 | **Idempotency.** HTTP idempotency keys and handler-level receipts, beyond inbox dedupe | Duplicate charges are a data-integrity failure, and e-commerce is the target use | 0.1 | Retried HTTP request returns the stored response; duplicate command runs once |
| 0.6 | **Outbox ordering fix** (built and merged: sequence assigned at commit instead of a relay watermark, see [ADR M2](../adr/M2-outbox-ordering.md)). Two transactions staging one ordering key cannot invert | Known defect recorded in ASSUMPTIONS; ordering guarantees in 2.2 build on it | 0.1 | Concurrency test that inverts today passes |
| 0.7 | **Messaging observability** (built on `wt/consumer-host`: publish, send and process spans, relay and consumer metrics, relay and store health checks; relay gauges for leases held, shards backing off and cycle age are built on `wt/publish-telemetry`; outbox backlog and oldest-age gauges, consumer in-flight and backlog gauges, settle and saga spans and opt-in baggage are built on `wt/retention`, [ADR M14](../adr/M14-retention-and-receiver-supervision.md), Accepted; the producer name from the wire profile on the producing span is not built). Spans (`StartActivity`) in relay and consumer, health checks, remaining metrics | There are no messaging traces today; operators cannot diagnose without them | 0.2 | One trace follows a message from publish to handler |

## Tier 1: features users compare first

| # | Work item | Why here | Depends on |
|---|---|---|---|
| 1.1 | **Durable local queues** (in-process, backed by the store) | Wolverine's main in-process selling point; a lightweight-profile feature that needs no broker | 0.2 |
| 1.2 | **Handler lifetimes** (singleton, scoped, transient). Built: `[HandlerLifetime]`, SNW0005, SNW0006, SNW0009 | Low effort, and it affects the performance claim. Scoped-only is a limit Mediator and DispatchR do not share | none; can start now |
| 1.3 | **Extension points**: custom publish strategy, routing conventions | Without them, teams with unusual rules cannot adopt. If rejected, record as a non-goal in an ADR | 0.1 |
| 1.4 | **Open-generic handlers**. Built for closed message types written in the project; SNW0007, SNW0008 | MediatR migration blocker; the compat page currently over-promises | none; generator work |
| 1.5 | **MediatR compatibility gaps**: `Send(object)`, stream requests, processors, exception handlers | Migration is the main adoption path for existing teams | 1.4 |

## Tier 1.5: adoption beside an existing messaging system

From the interop brief (SG-01 to SG-16); verdicts and reasoning in [interop-adoption.md](interop-adoption.md). Built before Tier 2 because these change public types that freeze at 1.0.

| # | Work item | Brief IDs | Depends on |
|---|---|---|---|
| 1.6 | String message ID and correlation ID, business key, wire profile abstraction, `Sinew.Interop` plain-properties profile, contract key from properties, body rules. **Built and merged** ([ADR M8](../adr/M8-string-identity-and-wire-profiles.md), [stages](stages.md#string-identity-and-wire-profiles-roadmap-1-6)); open: recordings from the adopter, a blob store, and verification against Service Bus | SG-01 to SG-05 | 0.1 (done), the current envelope and store streams |
| 1.7 | Consumer lifecycle: store-less mode, `OnSucceeded` and `OnFailed`, pluggable failure policy, settlement reason, description and properties. **Built and merged** ([ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md), [stages](stages.md#consumer-lifecycle-roadmap-1-7-and-0-3)); open: a transport that records settlement details (Service Bus), a run against a real broker | SG-08 to SG-11 | 0.2, 0.3 |
| 1.8 | Service Bus transport with existing-topology mode, Azure Functions trigger adapter. **Built and merged** ([ADR M12](../adr/M12-azure-service-bus-and-functions.md), Accepted; [stages](stages.md#azure-service-bus-transport-and-azure-functions-adapter-roadmap-1-8-m12)); emulator run done 2026-12-07 (opt-in, nightly workflow); open: a run against a real namespace, a Functions host run, ordering from contracts | SG-06, SG-07 | 1.6, 1.7 |
| 1.9 | Direct publish, messaging telemetry tags, Entra app-only caller option. **Built and merged** ([ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), Accepted; [stages](stages.md#direct-publish-messaging-telemetry-and-entra-app-only-callers-roadmap-19)); open: a real broker and a real Entra token | SG-12 to SG-14 | 0.7, 1.6 |
| 1.10 | Interop acceptance suite. **Built and merged** with **synthetic** fixtures over the fake Service Bus seam ([guide](../guide/messaging/interop-acceptance.md), [stages](stages.md#interop-acceptance-suite-roadmap-1-10)); open: recordings from the adopter (a fixtures folder and loader are ready, and its test skips while empty), a run against the emulator or a real namespace, a Functions host run | section 9 of the brief | 1.6 to 1.8 |

## Tier 2: the three requested features

Added at the product owner's request on 2026-12-06. All three run on the consumer host, so they follow 0.2.

| # | Work item | Notes |
|---|---|---|
| 2.1 | **Batch processing**: `IBatchHandler<T>`, `[Batch]`, `[Dedupe]`; size and time triggers, poison isolation, one transaction for effects and dedupe records. **Built and merged** ([ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md), Accepted; [stages](stages.md#batch-processing-and-ordered-consumption-roadmap-2-1-and-2-2)); `IBatchHandler<T>` is registered explicitly, `[Batch]` and `[Dedupe]` are not built, open: a real broker | First of the three: it is the smallest and exercises the consumer host. Copy Wolverine's size and trigger-time options only where the behaviour is sound |
| 2.2 | **Partitioned sequential messaging**: ordering per key, parallelism across keys. **Built and merged** (consumer side `OrderedByKey` on the in-memory transport, relay order checked by property tests; open: a real ordering broker, `RouteDescriptor.Ordered` from the relay, ordering across processes) | Needs the 0.6 ordering fix, or the guarantee is false |
| 2.3 | **Message-body encryption** for PCI-DSS, HIPAA and GDPR at-rest requirements above broker encryption: envelope-level AES-GCM, key-provider interface, key rotation | Sinew can supply the control. It cannot certify compliance; key custody and access policy stay with the operator. The Key Vault provider is built on `wt/keyvault` (package `Sinew.Messaging.KeyVault`, [ADR M9](../adr/M9-azure-key-vault-key-provider.md), Accepted 2026-12-07; not run against a real vault). Tests cover tampering, wrong key, rotation and nonce reuse. **Built and merged or reviewed:** see [ADR M6](../adr/M6-message-encryption.md); the Key Vault provider, the `[Encrypted]` attribute and SNW0601 are not built |

## Tier 3: breadth and verification

| # | Work item | Notes |
|---|---|---|
| 3.1 | Saga extras: `Reply`, resequencer, scatter-gather; state machines and routing slips decided in the saga design | Candidates, not commitments |
| 3.2 | Stream ingestion: Kafka or Event Hubs into handlers; no stream-processing engine of our own | Windowing and stateful stream operators belong to an existing runtime (same reasoning as ADR A1). Depends on a Kafka or Event Hubs transport |
| 3.3 | **EF Core store** (joins the application's `DbContext` transaction; SQL Server and PostgreSQL providers). **In version 1.0**, ordered right after 0.1 | Dedicated ADO.NET SQL Server store only after 1.0 |
| 3.4 | CLI beyond manifest and explain: topology, environment check, quarantine commands | Quarantine commands ship with 0.3 |
| 3.5 | Native AOT publish of the messaging packages, with Npgsql; benchmarks on a quiet machine; `packages.lock.json` and locked-mode restore; coverage for new assemblies | **Built and merged:** lock files and locked-mode CI restore; `samples/MessagingAot` publishes with Native AOT and runs end to end on PostgreSQL and Azurite (0 warnings, `net10.0`, win-x64); package metadata and pack checks (see [stages](stages.md#production-hardening)). Benchmarks and coverage for new assemblies are not done. Claims in the docs stay unmade until measured |
| 3.6 | Decisions to record, not assumed builds: monitoring UI, kill switch, gRPC binding, other DI containers, type-forwarding aliases, Redis, NATS and Pulsar transports (accept the gap or route through Dapr), MySQL, Oracle and RavenDB stores | Each gets an ADR with an answer |

## Azure stack (after Tier 0 to 3 are verified)

1. Azure Service Bus transport, passing the transport conformance kit.
1. Azure Storage Queues transport (in version 1.0, see [v1-plan](v1-plan.md)), passing the same kit against Azurite. Declared limits: no topics, no ordering guarantee, no native dead-letter, 64 KB messages. Built and tested against Azurite on the `wt/storage-queues` branch; see [stages](stages.md) and [ADR M7](../adr/M7-azure-storage-queues.md). Not run against a real storage account.
2. Azure SQL (SQL Server) store, then Cosmos DB store, passing the store kit.
3. Key Vault key provider for 2.3 (built on `wt/keyvault`, [ADR M9](../adr/M9-azure-key-vault-key-provider.md), Accepted 2026-12-07; tested against a fake `CryptographyClient`, not a real vault) and Entra ID caller identity (not built).
4. Azure Monitor and OpenTelemetry export.
5. Azure Functions and Container Apps hosting.
6. Durable Task and Microsoft Agent Framework bridge (ADR A1): Sinew as the policy-checked tool layer and the idempotent side-effect layer, never a rewrite of the durable runtime.

Kafka and RabbitMQ are cloud-neutral and may come earlier if a user needs them. Amazon and Google support are plans only until the Azure stack is verified.

## Documentation track (runs alongside everything)

| # | Work item | Notes |
|---|---|---|
| D1 | **Rewrite the docs so they are understandable and human-readable.** Plain sentences, one idea per paragraph, the shortest example that works, terms defined where first used, no filler. The style must be Sinew's own: do not copy Wolverine's page structure, headings, phrasing or examples. Study what makes a page easy to follow, then write from the code and the design | The old pages were written to a design and then corrected; this rewrite starts from what the code does. Review each page against a reader who has never heard of Sinew, and run the sample checker so every snippet compiles |
| D2 | Commercial-grade structure for solution architects, CTOs and developers, with diagrams embedded, not linked | Decision pages come first: when to choose Sinew, when not to, comparison against the alternatives in the parity matrix |
| D3 | Migration guides: from MediatR, Wolverine, Mediator.Net, MassTransit | Only claim what compiles; the compat page is corrected with 1.4 and 1.5 |
| D4 | eBay-style bidding ebook | After Tier 2, because it needs batching, ordering and sagas |
| D5 | **End-to-end e-commerce sample with .NET Aspire. In version 1.0** | **Built** as `samples/AspireShop` (AppHost, order API, inventory, notifications saga) with a headless end-to-end test and a [guide page](../guide/samples/aspire-shop.md). On Storage Queues and Azurite: Service Bus is shown as configuration only because its emulator licence is not open source. Not run in a cloud or on Linux; see the stages page |
| D6 | Keep `stages.md`, README and the guides in step with the code in every change | Rule is in engineering-standards.md |
| D7 | `CHANGELOG.md` and a local `v0.1.0-preview.1` tag, never pushed | After Tier 0 |

## Why this order, in short

- **Tier 0 first** because it is both the biggest adoption blocker and the base for everything else. A messaging framework whose events do not reach the outbox through the dispatcher is not one yet.
- **0.3 before the three requested features** because a batch or partition that fails with no quarantine can stop a shard. Safeguards go in before features that increase throughput.
- **0.6 before 2.2** because ordering guarantees built on an outbox that can invert order would be wrong.
- **Batching, then partitioning, then encryption** within Tier 2: batching is the smallest and proves the consumer host; partitioning needs the ordering fix; encryption touches the envelope, so it is safest after the envelope has been used by the earlier items.
- **Handler lifetimes and open generics are cheap** and block migration claims, so they run in parallel with Tier 0 because they do not touch the messaging code.
- **Azure after the core** because the user decided it, and because the conformance kits make each adapter a bounded task once the SPI is proven in Tier 0.

## What is not promised

No date is given. Every item names its verification, and an item is not moved to "built" in [stages](stages.md) until that verification has run. Items under 3.6 are decisions, and the answer may be "not built".
