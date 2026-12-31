# Roadmap

What is built, what comes after 1.0, and what is only a decision to make. [Stages](stages.md) records how each built item was verified. The [version 1.0 plan](v1-plan.md) lists the release gates. The [feature-parity matrix](feature-parity.md) compares Sinew with other libraries.

Updated 2027-01-01, against `develop`.

## Where things stand

Every feature in the 1.0 scope is built and merged. `1.0.0-rc.1` and `1.0.0-rc.1.3` are on NuGet as pre-releases with all 17 packages (`1.0.0-rc.1.1` and `1.0.0-rc.1.2` reached it only in part; do not use them). `1.0.0-rc.2` and `1.0.0-rc.3` are on NuGet as pre-releases with all 18 packages, and `1.0.0`, the first stable release, was published on 2026-12-14 with all 18. `1.1.0-rc.1`, the first release candidate of 1.1, was published on 2026-12-29 with 23 packages, and `1.1.0-rc.2` on 2027-01-01 with the same 23. Package validation fails a pack that removes or changes an API that `1.1.0-rc.2` shipped. The RabbitMQ transport (`Sinew.Transport.RabbitMq`, the 18th package) was added to the 1.0 scope on 2026-12-10 at the owner's request. It is built and tested against a RabbitMQ container, and it shipped in `1.0.0-rc.2`, so that its API and package are exercised from nuget.org before 1.0.

The release gates in the [version 1.0 plan](v1-plan.md) are met or deferred by owner decision. The MassTransit and Mediator.Net migration guides were tried once each on an open-source project, not on a production application; the owner decided on 2026-12-11 that this closes gate 8, and the 1.0 notes say so.

## How priority is decided

Four questions, asked in this order. An item moves up when the answer to an earlier question is yes.

1. **Does other work wait for it?** Dependencies decide order before anything else.
2. **Does its absence stop someone adopting Sinew?** Compared with MediatR, Wolverine and the others, which missing item makes a team say "not yet"? Those come before features that only add polish.
3. **Can it lose or corrupt data, or weaken security?** Quarantine, idempotency and encryption protect production data. A missing convenience costs time; a missing safeguard costs an incident.
4. **What does it cost to build and keep correct?** Cheap items that unblock others go first. Expensive items that nobody has asked for yet are decisions, not commitments.

The delivery order set on 2026-12-06 still applies: the core first, then the Azure stack, then plans only for other clouds.

## Built for 1.0

The numbers are the item IDs that other pages refer to. "Built" means the code is on `develop`; the verification is in [stages](stages.md).

| # | Item | Decision record |
|---|---|---|
| 0.1 | Dispatcher to outbox: `PublishAsync` stages integration events in the caller's transaction; `[Message]` routes; `AddSinewMessaging()` | [ADR M1](../adr/M1-dispatcher-to-outbox.md) |
| 0.2 | Consumer host: relay, consumers, saga purge and retention as hosted services; drain on stop; lease takeover; receiver restart | [ADR M3](../adr/M3-consumer-host.md), [M14](../adr/M14-retention-and-receiver-supervision.md) |
| 0.3 | Failure policies, quarantine and replay: store-backed quarantine, `QuarantineService`, `MapSinewQuarantine` endpoints, `sinew quarantine` commands; an unreadable outbox row blocks only its own shard | [ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md), [M14](../adr/M14-retention-and-receiver-supervision.md), [M16](../adr/M16-quarantine-operator-endpoints-and-cli.md) |
| 0.4 | Scheduling: `IMessageScheduler` (schedule, cancel) and recurring schedules (`Every`, `Cron`) | [ADR M5](../adr/M5-scheduling-and-idempotency.md) |
| 0.5 | Idempotency: `IdempotentExecutor` receipts and `.WithIdempotency()` on `MapCommand` | [ADR M5](../adr/M5-scheduling-and-idempotency.md) |
| 0.6 | Outbox ordering: the sequence is assigned at commit, so two transactions cannot invert a key's order | [ADR M2](../adr/M2-outbox-ordering.md) |
| 0.7 | Messaging observability: spans, metrics, gauges, health checks, opt-in baggage | [ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), [M14](../adr/M14-retention-and-receiver-supervision.md) |
| 1.2 | Handler lifetimes (`[HandlerLifetime]`) | |
| 1.4 | Open-generic handlers, for closed message types written in the project | |
| 1.6 | String message and correlation IDs, business key, wire profiles, `Sinew.Interop` plain-properties profile | [ADR M8](../adr/M8-string-identity-and-wire-profiles.md) |
| 1.7 | Consumer lifecycle: store-less mode, `OnSucceeded` and `OnFailed`, pluggable failure policy, settlement reason and properties | [ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md) |
| 1.8 | Service Bus transport with existing-topology mode, Azure Functions trigger adapter | [ADR M12](../adr/M12-azure-service-bus-and-functions.md) |
| 1.9 | Direct publish, messaging telemetry tags, Entra app-only callers | [ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md) |
| 1.10 | Interop acceptance suite, with synthetic fixtures | [guide](../guide/messaging/interop-acceptance.md) |
| 2.1 | Batch processing: `IBatchHandler<T>`, registered with `SubscribeBatch<T>` | [ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md) |
| 2.2 | Ordered consumption per key (`OrderedByKey`) | [ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md) |
| 2.3 | Message-body encryption (AES-GCM, key-provider interface, rotation) and the Key Vault key provider | [ADR M6](../adr/M6-message-encryption.md), [M9](../adr/M9-azure-key-vault-key-provider.md) |
| 3.3 | EF Core store: joins the application's `DbContext` transaction; SQL Server and PostgreSQL | [ADR M4](../adr/M4-efcore-store.md) |
| 3.4 | CLI: `manifest`, `manifest check`, `explain`, `quarantine list`, `show`, `replay`, `discard` | [ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md) |
| | Azure Storage Queues transport | [ADR M7](../adr/M7-azure-storage-queues.md) |
| 3.5 | Lock files and locked restore, Native AOT for the verified set of seven packages, package and reproducible-pack checks | [stages](stages.md#production-hardening) |
| D1 to D3, D5 | Rewritten docs, decision pages, migration guides (MediatR, Wolverine, MassTransit, NServiceBus, Mediator.Net), and the Aspire e-commerce sample | [guide](../guide/samples/aspire-shop.md) |

## Built after 1.0

In the release candidate `1.1.0-rc.1`. None of it has run against a real Azure service.

| Item | Decision record |
|---|---|
| Azure Event Hubs transport | [ADR M20](../adr/M20-azure-event-hubs-transport.md) |
| Azure Cosmos DB store | [ADR M21](../adr/M21-cosmos-db-store.md) |
| Claim check, with Azure Blob Storage | [ADR M19](../adr/M19-claim-check.md) |
| Azure Monitor and Container Apps hosting packages | [ADR M22](../adr/M22-azure-hosting-packages.md) |
| OWASP Top 10 of 2025: assessment and fixes | [page](../guide/security/owasp-top-10.md), [threat model](threat-model.md) F20 to F31 |

## After 1.0

No date is given for any item. The order below is the order of the four questions above.

### 1. Verification that 1.0 did not have

These are runs, not code. Each needs something that was not available: an Azure subscription, a quiet machine, a recording from an adopter.

| Item | What it needs |
|---|---|
| `[Idempotent]` on a command | Recommended on 2026-12-23: do not build. The key and its policy belong to the HTTP route (`.WithIdempotency()`), and the inbox covers the message path ([ADR M5, addendum](../adr/M5-scheduling-and-idempotency.md#addendum-2026-12-23-the-idempotent-attribute)) |
| `[Batch]` on a batch handler | Recommended on 2026-12-23: do not build. Batch sizes belong to the subscription and have to fit the broker ([ADR M13, addendum](../adr/M13-batch-processing-and-ordered-consumption.md#addendum-2026-12-23-batch-and-dedupe-attributes)) |
| `[Dedupe]` on a handler | Recommended on 2026-12-23: do not build. The inbox records per consumer, so handlers of one subscription cannot differ (same addendum) |
| Real Azure runs: Service Bus, Storage Queues, Key Vault, an Entra token | An Azure subscription (release gate 2) |
| Benchmarks against MediatR, Mediator and DispatchR, plus relay and consumer throughput | A pinned machine (gate 4) |
| A 24-hour soak run with injected faults | A machine that stays on (gate 6) |
| Interop fixtures recorded from a real system; the quarantine endpoints behind a real identity provider; a Functions host run | An adopter or a test tenant |
| A cryptography review of the encryption design | A reviewer with applied cryptography experience |
| The MassTransit and Mediator.Net migration guides tried on a production application | An application that uses one of them |

### 2. Gaps in built features

Each is named in the status box of its page. The ones that can lose data or weaken security come first.

- **Parking an ordering key in the store** behind a retried or quarantined message, so that its later messages wait across restarts and processes. `OrderedByKey` holds a key in memory while a message is retried. It needs a parked-key state in every store ([ADR M18](../adr/M18-outbox-quarantine.md)).
- **Ordering across processes** on a transport that hands one key to several receivers. RabbitMQ (one active consumer) and Service Bus sessions keep a key at one receiver already.
- **Found by the migration trials (2026-12-10), documented in the migration guides:**
  - `ShareContextWithHandlers` of the EF Core store, which makes a `DbContext` injected into a handler the consumer's transaction context, is off by default to keep the behaviour of 1.0. Turning it on by default needs 2.0.
  - No caller adapter for SignalR hub methods, which run in a scope of their own.

### 3. New adapters and stores

- A dedicated ADO.NET SQL Server store, if benchmarks show the EF Core overhead matters on the relay path.
- `[PersonalData]` is built as a label that SNW0601 checks; redaction is not.
- A Kafka transport, which is cloud-neutral and may come earlier if a user needs it; then Amazon and Google, which stay plans until the Azure stack is verified against real services.
- An MQTT transport only if an adopter cannot bridge MQTT to a queue, or needs to send commands to devices. Receiving through RabbitMQ's MQTT plugin is built and tested ([ADR M17, addendum](../adr/M17-rabbitmq-transport.md#addendum-2026-12-24-the-routing-key-and-mqtt)). Event Grid as the bridge is not tested.
- AWS KMS and Google Cloud KMS key providers.
- The eBay-style bidding ebook (D4), which needs batching, ordering and sagas.

## Decisions, not commitments

Each of these needs an ADR with an answer, and the answer may be "not built". Where a row names an ADR, its answer is a recommendation by the implementer that the owner has not reviewed.

| Item | Why it is open |
|---|---|
| Durable local queues (1.1) | Wolverine's in-process selling point; a lightweight-profile feature that needs no broker |
| Extension points: custom publish strategy, routing conventions (1.3) | Teams with unusual rules cannot adopt without them. If rejected, record the non-goal |
| MediatR compatibility gaps (1.5): `Send(object)`, stream requests, processors, exception handlers | Code that uses them fails to compile against `Sinew.Compat.MediatR`; the [migration page](../introduction/from-mediatr.md) lists what is supported |
| Saga extras (3.1): `Reply`, resequencer, scatter-gather, state machines, routing slips | Candidates only |
| Stream ingestion (3.2): Kafka or Event Hubs into handlers | Windowing and stateful operators belong to an existing runtime (ADR A1); the Event Hubs transport is built |
| Durable Task and Microsoft Agent Framework bridge (ADR A1) | Sinew as the policy-checked tool layer and the idempotent side-effect layer, never a rewrite of the durable runtime |
| Monitoring UI, kill switch, gRPC binding, other DI containers, type-forwarding aliases | Not designed |
| An endpoint for the messaging topology and `sinew topology --url` ([ADR T1](../adr/T1-topology-and-environment-check.md)) | Recommendation: do not build it until a user asks. The topology changes only with a release, so the file from the build says the same, and an endpoint shows internal names. If built, it takes a required policy as `MapSinewQuarantine` does. Proposed by the implementer on 2026-12-23, not reviewed |
| Role assignments, Bicep or Terraform from the topology, and a comparison with a broker (ADR T1) | Recommendation: do not build them. They need the scope, the principal and the credentials, which the tool does not have and should not ask for. The rights in `topology.json` are data a template can read. Proposed by the implementer on 2026-12-23, not reviewed |
| A check of the broker, the database schema or credentials in `sinew environment check` (ADR T1) | Recommendation: do not build it. The tool would need the service's configuration and secrets; the host checks these at start. Proposed by the implementer on 2026-12-23, not reviewed |
| Redis, NATS and Pulsar transports; MySQL, Oracle and RavenDB stores | Accept the gap or route through Dapr |

## What is not promised

No date is given. Every item names its verification, and an item is not moved to "built" in [stages](stages.md) until that verification has run.
