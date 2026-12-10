# Roadmap and implementation plan

This page turns the gaps in the [feature-parity matrix](feature-parity.md) into ordered work. It states why each item sits where it does, what it depends on, how it is verified, and what is still open. [Stages](stages.md) records what exists and how it was verified. The [version 1.0 plan](v1-plan.md) says which items are in 1.0 and lists the release gates.

## How priority is decided

Four questions, asked in this order. An item moves up when the answer to an earlier question is yes.

1. **Does other work wait for it?** Dependencies decide order before anything else. Building batching before a consumer host exists would mean writing it twice.
2. **Does its absence stop someone adopting Sinew?** Compared with MediatR, Wolverine and the others, which missing item makes a team say "not yet"? Those come before features that only add polish.
3. **Can it lose or corrupt data, or weaken security?** Quarantine, idempotency and encryption protect production data. A missing convenience costs time; a missing safeguard costs an incident.
4. **What does it cost to build and keep correct?** Cheap items that unblock others go first. Expensive items that nobody has asked for yet are decisions, not commitments.

The delivery order set on 2026-12-06 still applies: the core first, then the Azure stack, then plans only for other clouds. Everything in Tier 0 to 3 below belongs to the core.

## Where things stand

Updated 2026-12-09, against `develop`. Tiers 0 to 2 and the Azure items in the 1.0 scope are built and merged. `1.0.0-rc.1` (2026-12-08) and `1.0.0-rc.1.3` (2026-12-10) were published to NuGet as pre-releases with all 17 packages; rc.1.1 and rc.1.2 reached it only in part. Package validation now fails a pack that removes or changes an API that rc.1.3 shipped.

Every 1.0 feature is built. What is left is milestone M5 and the release gates in the [version 1.0 plan](v1-plan.md).

In the tables below, "Built" means the code is on `develop`. "Open" names what is not built. [Stages](stages.md) has the verification behind each item.

## Tier 0: make the messaging core a framework

| # | Work item | Why here | Depends on | Done when | Status |
|---|---|---|---|---|---|
| 0.1 | **Dispatcher to outbox.** `PublishAsync` stages integration events in the caller's transaction; `[Message]` routes; `AddSinewMessaging()` plus `UsePostgreSql()` registration | Every messaging competitor has this integrated. It is the reason to pick a messaging framework over a dispatcher | Stage 3 slice | A sample publishes in a PostgreSQL transaction, the relay sends it, a consumer handles it, with a crash test between commit and send | **Built** ([ADR M1](../adr/M1-dispatcher-to-outbox.md)). Open: contract registration by the generator (each contract is registered with `AddContract<T>`), `[OrderingKey]` on a property |
| 0.2 | **Consumer host.** Hosted services that run the relay, consumers, saga purge and retention; start, stop and drain | Batching, partitioning, local queues and scheduling all run inside it | 0.1 | Graceful shutdown drains in-flight messages; a second host instance takes over leases | **Built** ([ADR M3](../adr/M3-consumer-host.md), [ADR M14](../adr/M14-retention-and-receiver-supervision.md)), with retention and receiver restart. Open: sagas as host subscriptions (a saga is wired by hand with `SagaHost`; an `AddSaga` registration is planned for 1.1), a hosted loop for recurring schedules (nothing calls `RecurringScheduler.RunAsync`) |
| 0.3 | **Error policies, quarantine and replay.** Retry, delay and discard rules per exception; poison messages stored, listed and replayable; circuit breaker | Data-loss risk. A claimed row with an unreadable envelope stops its shard. Wolverine, MassTransit, NServiceBus and CAP all offer operator replay | 0.2 | A poison message is parked, other messages on the shard continue, an operator replays it with a CLI command | **Built** ([ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md), [ADR M14](../adr/M14-retention-and-receiver-supervision.md), [ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md)): failure policies, store-backed quarantine in the in-memory, PostgreSQL and EF Core stores, `QuarantineService` with a record of who replayed or discarded, a tenant filter, retention of resolved records, `MapSinewQuarantine` endpoints and `sinew quarantine list`, `show`, `replay` and `discard`. An unreadable outbox row blocks only its own shard. Open: replay rate limits and fingerprint grouping, a circuit breaker, parking an ordering key behind a retried message, an outbox quarantine (deferred to 1.1, [decisions](v1-decisions.md) item 3) |
| 0.4 | **Scheduling API.** `ScheduleAsync`, cancel, recurring schedules | The store and saga timeouts already do the hard part, so exposing it is cheap | 0.2 | Scheduled and cancelled messages survive a restart | **Built** ([ADR M5](../adr/M5-scheduling-and-idempotency.md)): `IMessageScheduler` (schedule, cancel), recurring schedules (`Every`, `Cron`). Open: the hosted recurring loop (see 0.2), overlap, pause and time zones, a cancellation tombstone, recurring schedules on the EF Core store |
| 0.5 | **Idempotency.** HTTP idempotency keys and handler-level receipts, beyond inbox dedupe | Duplicate charges are a data-integrity failure, and e-commerce is the target use | 0.1 | Retried HTTP request returns the stored response; duplicate command runs once | **Built** ([ADR M5](../adr/M5-scheduling-and-idempotency.md)): `IdempotentExecutor` receipts, `.WithIdempotency()` on `MapCommand`; retention purges expired receipts. Open: `[Idempotent]`, receipts on the EF Core store |
| 0.6 | **Outbox ordering fix.** Two transactions staging one ordering key cannot invert | Known defect recorded in ASSUMPTIONS; ordering guarantees in 2.2 build on it | 0.1 | Concurrency test that inverts today passes | **Built** ([ADR M2](../adr/M2-outbox-ordering.md)): the sequence is assigned at commit |
| 0.7 | **Messaging observability.** Spans (`StartActivity`) in relay and consumer, health checks, remaining metrics | There were no messaging traces; operators cannot diagnose without them | 0.2 | One trace follows a message from publish to handler | **Built** ([ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), [ADR M14](../adr/M14-retention-and-receiver-supervision.md)): `create`, `send`, `publish`, `process`, `settle` and saga spans; relay, consumer, outbox backlog and receiver metrics and gauges; relay, store and receiver health checks; opt-in baggage. Open: a producer name from the wire profile on the producing span; settle spans and consumer backlog on the Service Bus transport |

## Tier 1: features users compare first

| # | Work item | Why here | Depends on | Status |
|---|---|---|---|---|
| 1.1 | **Durable local queues** (in-process, backed by the store) | Wolverine's main in-process selling point; a lightweight-profile feature that needs no broker | 0.2 | **Not built.** Not in 1.0 |
| 1.2 | **Handler lifetimes** (singleton, scoped, transient) | Low effort, and it affects the performance claim. Scoped-only is a limit Mediator and DispatchR do not share | none | **Built**: `[HandlerLifetime]`, SNW0005, SNW0006, SNW0009 |
| 1.3 | **Extension points**: custom publish strategy, routing conventions | Without them, teams with unusual rules cannot adopt. If rejected, record as a non-goal in an ADR | 0.1 | **Not built**, and no ADR records it as a non-goal. Not in 1.0 |
| 1.4 | **Open-generic handlers** | MediatR migration blocker | none | **Built** for closed message types written in the project; SNW0007, SNW0008 |
| 1.5 | **MediatR compatibility gaps**: `Send(object)`, stream requests, processors, exception handlers | Migration is the main adoption path for existing teams | 1.4 | **Not built.** Code that uses them fails to compile against `Sinew.Compat.MediatR` ([migration page](../introduction/from-mediatr.md)). 1.0 includes only the compatibility list on that page |

## Tier 1.5: adoption beside an existing messaging system

From the interop brief (SG-01 to SG-16); verdicts and reasoning in [interop-adoption.md](interop-adoption.md). Built before Tier 2 because these change public types that froze at 1.0.

| # | Work item | Brief IDs | Depends on | Status |
|---|---|---|---|---|
| 1.6 | String message ID and correlation ID, business key, wire profile abstraction, `Sinew.Interop` plain-properties profile, contract key from properties, body rules | SG-01 to SG-05 | 0.1 | **Built** ([ADR M8](../adr/M8-string-identity-and-wire-profiles.md)). Open: recordings from the adopter, a blob store for the claim check, a real Service Bus namespace |
| 1.7 | Consumer lifecycle: store-less mode, `OnSucceeded` and `OnFailed`, pluggable failure policy, settlement reason, description and properties | SG-08 to SG-11 | 0.2, 0.3 | **Built** ([ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md)). The Service Bus transport records the reason, description and properties on dead-letter. Open: a run against a real broker |
| 1.8 | Service Bus transport with existing-topology mode, Azure Functions trigger adapter | SG-06, SG-07 | 1.6, 1.7 | **Built** ([ADR M12](../adr/M12-azure-service-bus-and-functions.md)). Run against the Service Bus emulator on 2026-12-07 (opt-in, nightly workflow). Open: a real namespace, a Functions host run, ordering from contracts |
| 1.9 | Direct publish, messaging telemetry tags, Entra app-only caller option | SG-12 to SG-14 | 0.7, 1.6 | **Built** ([ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md)). Open: a real broker, a real Entra token |
| 1.10 | Interop acceptance suite | section 9 of the brief | 1.6 to 1.8 | **Built** with **synthetic** fixtures ([guide](../guide/messaging/interop-acceptance.md)); the filter-routing scenario also ran against the emulator. Open: recordings from the adopter (the loader is ready and its test skips while the folder is empty), a real namespace, a Functions host run |

## Tier 2: the three requested features

Added at the product owner's request on 2026-12-06. All three run on the consumer host, so they follow 0.2.

| # | Work item | Notes | Status |
|---|---|---|---|
| 2.1 | **Batch processing**: `IBatchHandler<T>`, `[Batch]`, `[Dedupe]`; size and time triggers, poison isolation, one transaction for effects and dedupe records | First of the three: it is the smallest and exercises the consumer host. Copy Wolverine's size and trigger-time options only where the behaviour is sound | **Built** ([ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md)): `IBatchHandler<T>`, registered with `SubscribeBatch<T>`. Open: `[Batch]`, `[Dedupe]`, discovery of batch handlers by the generator, item-level reject, a real broker |
| 2.2 | **Partitioned sequential messaging**: ordering per key, parallelism across keys | Needs the 0.6 ordering fix, or the guarantee is false | **Built** ([ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md)): `OrderedByKey` on the consumer side; relay order checked by property tests. Open: `SenderDescriptor.Ordered` set by the relay, ordering across processes, a real ordering broker |
| 2.3 | **Message-body encryption** for PCI-DSS, HIPAA and GDPR at-rest requirements above broker encryption: envelope-level AES-GCM, key-provider interface, key rotation | Sinew can supply the control. It cannot certify compliance; key custody and access policy stay with the operator. Tests cover tampering, wrong key, rotation and nonce reuse | **Built** ([ADR M6](../adr/M6-message-encryption.md)), with the Key Vault key provider in `Sinew.Messaging.KeyVault` ([ADR M9](../adr/M9-azure-key-vault-key-provider.md)). Open: `[Encrypted]`, SNW0601, a run against a real Key Vault, an independent cryptography review |

## Tier 3: breadth and verification

| # | Work item | Notes | Status |
|---|---|---|---|
| 3.1 | Saga extras: `Reply`, resequencer, scatter-gather; state machines and routing slips decided in the saga design | Candidates, not commitments | **Not built** |
| 3.2 | Stream ingestion: Kafka or Event Hubs into handlers; no stream-processing engine of our own | Windowing and stateful stream operators belong to an existing runtime (same reasoning as ADR A1). Depends on a Kafka or Event Hubs transport | **Not built**: no Kafka or Event Hubs transport exists |
| 3.3 | **EF Core store** (joins the application's `DbContext` transaction; SQL Server and PostgreSQL providers). In version 1.0 | Dedicated ADO.NET SQL Server store only after 1.0 | **Built** ([ADR M4](../adr/M4-efcore-store.md)). The conformance kit passes on PostgreSQL and on SQL Server (LocalDB, and the SQL Server 2022 Linux container in CI). Open: Azure SQL, recurring schedules and receipts (0.4, 0.5) |
| 3.4 | CLI beyond manifest and explain: topology, environment check, quarantine commands | Quarantine commands ship with 0.3 | **Partly built.** `sinew` has `manifest`, `manifest check`, `explain` and `quarantine list`, `show`, `replay`, `discard` ([ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md)). Not built: `topology`, the environment check |
| 3.5 | Native AOT publish of the messaging packages, with Npgsql; benchmarks on a quiet machine; `packages.lock.json` and locked-mode restore; coverage for new assemblies | Claims in the docs stay unmade until measured | **Partly built**: lock files and locked restore in CI; `samples/MessagingAot` publishes with Native AOT and runs on PostgreSQL and Azurite (0 warnings, `net10.0`); package metadata, content and reproducible-pack checks (see [stages](stages.md#production-hardening)). Open: benchmarks on a quiet machine (release gate 4), coverage for the new assemblies |
| 3.6 | Decisions to record, not assumed builds: monitoring UI, kill switch, gRPC binding, other DI containers, type-forwarding aliases, Redis, NATS and Pulsar transports (accept the gap or route through Dapr), MySQL, Oracle and RavenDB stores | Each gets an ADR with an answer | **Open**: no ADR has been written for any of them |

## Azure stack

1. **Azure Service Bus transport.** Built (1.8). Passes the transport conformance kit against a fake client and against the Service Bus emulator. Not run against a real namespace.
1. **Azure Storage Queues transport** (in 1.0, see [v1-plan](v1-plan.md)). Built ([ADR M7](../adr/M7-azure-storage-queues.md)). Passes the same kit against Azurite. Declared limits: no topics, no ordering guarantee, no native dead-letter, 64 KB messages. Not run against a real storage account.
1. **Azure SQL (SQL Server) store, then Cosmos DB store.** SQL Server is covered by the EF Core store (3.3); Azure SQL is not verified. The Cosmos DB store is not built and comes after 1.0.
1. **Key Vault key provider and Entra ID caller identity.** The Key Vault provider for 2.3 is built ([ADR M9](../adr/M9-azure-key-vault-key-provider.md)) and tested against a fake `CryptographyClient`, not a real vault. Entra app-only callers are built in `Sinew.AspNetCore` (1.9). Entra ID caller identity beyond the HTTP adapter is not built.
1. **Azure Monitor and OpenTelemetry export.** Sinew emits traces and metrics through `System.Diagnostics`, which OpenTelemetry exporters read. No Azure Monitor package exists.
1. **Azure Functions and Container Apps hosting.** The Functions trigger adapter for Service Bus is built (1.8). Container Apps hosting packages are not built.
1. **Durable Task and Microsoft Agent Framework bridge** (ADR A1): Sinew as the policy-checked tool layer and the idempotent side-effect layer, never a rewrite of the durable runtime. Not built.

Kafka and RabbitMQ are cloud-neutral and may come earlier if a user needs them. Amazon and Google support are plans only until the Azure stack is verified.

## Documentation track (runs alongside everything)

| # | Work item | Notes | Status |
|---|---|---|---|
| D1 | **Rewrite the docs so they are understandable and human-readable.** Plain sentences, one idea per paragraph, the shortest example that works, terms defined where first used, no filler. The style must be Sinew's own: do not copy Wolverine's page structure, headings, phrasing or examples. Study what makes a page easy to follow, then write from the code and the design | The old pages were written to a design and then corrected; this rewrite starts from what the code does. Review each page against a reader who has never heard of Sinew, and run the sample checker so every snippet compiles | **Rewrite merged** (the `wt/docs-*` branches). The outside docs review of 2026-12-10 counts as the review by a reader who has not read the design (owner decision, release gate 8) |
| D2 | Commercial-grade structure for solution architects, CTOs and developers, with diagrams embedded, not linked | Decision pages come first: when to choose Sinew, when not to, comparison against the alternatives in the parity matrix | **Built**: decision pages (`introduction/choosing.md`, `introduction/capabilities.md`) and diagrams embedded with reading notes |
| D3 | Migration guides: from MediatR, Wolverine, Mediator.Net, MassTransit | Only claim what compiles | **Written**: MediatR (`introduction/from-mediatr.md`, `use-cases/migrating-from-mediatr.md`), Wolverine, MassTransit and NServiceBus (`from-wolverine.md`), MassTransit (`from-masstransit.md`) and Mediator.Net (`from-mediator-net.md`). Their samples are compiled; statements about the other frameworks come from their public documentation and were not tested against a real system or recording |
| D4 | eBay-style bidding ebook | After Tier 2, because it needs batching, ordering and sagas | **Not started.** After 1.0 |
| D5 | **End-to-end e-commerce sample with .NET Aspire. In version 1.0** | On Storage Queues and Azurite. Service Bus is shown as configuration only because its emulator licence is not open source | **Built** as `samples/AspireShop` with six headless end-to-end tests and a [guide page](../guide/samples/aspire-shop.md). Open for release gate 8: it references the source projects, not the released packages; it does not show ordering per key; it has not run on Linux or in a cloud |
| D6 | Keep `stages.md`, README and the guides in step with the code in every change | Rule is in engineering-standards.md | **Ongoing** |
| D7 | `CHANGELOG.md` and a local `v0.1.0-preview.1` tag, never pushed | After Tier 0 | **Superseded.** `CHANGELOG.md` exists. No preview tag was made; `v1.0.0-rc.1` and `v1.0.0-rc.1.1` were published instead |

## Why this order, in short

Tiers 0 to 2 were built in this order.

- **Tier 0 first** because it is both the biggest adoption blocker and the base for everything else. A messaging framework whose events do not reach the outbox through the dispatcher is not one yet.
- **0.3 before the three requested features** because a batch or partition that fails with no quarantine can stop a shard. Safeguards go in before features that increase throughput.
- **0.6 before 2.2** because ordering guarantees built on an outbox that can invert order would be wrong.
- **Batching, then partitioning, then encryption** within Tier 2: batching is the smallest and proves the consumer host; partitioning needs the ordering fix; encryption touches the envelope, so it is safest after the envelope has been used by the earlier items.
- **Handler lifetimes and open generics are cheap** and block migration claims, so they ran in parallel with Tier 0 because they do not touch the messaging code.
- **Azure after the core** because the user decided it, and because the conformance kits make each adapter a bounded task once the SPI is proven in Tier 0.

## What is not promised

No date is given. Every item names its verification, and an item is not moved to "built" in [stages](stages.md) until that verification has run. Items under 3.6 are decisions, and the answer may be "not built".
