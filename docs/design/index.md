---
title: Technical design
description: "Overview of the Sinew technical design: goals, component map, request and message paths, invariants, and which parts are built."
type: design
area: introduction
verified: 0e051d9
---

# Technical design

::: info Status
Built: the dispatcher and pipeline, the source generator, the access guard, the messaging core (envelope, outbox, relay, consumer host, inbox, sagas, scheduling, idempotency, quarantine, retention), the in-memory, Azure Storage Queues and Azure Service Bus transports, the PostgreSQL and EF Core stores (SQL Server and PostgreSQL), message-body encryption and `Sinew.Testing`. Tested on .NET 10 and .NET 11. Not built: adaptive admission and rate limits, the manifest bindings, contracts and startup check, a change-data-capture relay, Kafka, RabbitMQ, SQS, Pub/Sub and Event Hubs transports, Cosmos DB, the MCP and IoT adapters, the tenant catalog and every cloud outside Azure. Each design page has its own banner that says which of its sections are built. The authority on what exists is [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) and the code.
:::

This section is for framework contributors and for architects reviewing Sinew. The guide explains how to use each feature. These pages explain how it works: the data structures, algorithms, invariants, failure analysis and performance budget behind it.

These pages state the design. Part of it is built and part is not, and each page says which. Every number on these pages is a design target, not a measured result. Measurements are on the benchmarks pages and name their machine.

## Purpose

Sinew replaces MediatR for in-process dispatch and gives the same pipeline, guarantees and telemetry to cross-service messaging. It has three layers that a service opts into:

1. **Core.** Source-generated in-process dispatch with a MediatR-like API, no reflection at runtime, and an admission stage for overload.
2. **Policy.** Every route has an access level. The dispatcher enforces it, the generator records it in a manifest, and CI diffs the manifest on every pull request.
3. **Messaging.** A transactional outbox, pluggable duplicate handling and lightweight sagas that behave the same on every transport. Transports and stores are thin adapters chosen in configuration.

The design follows one rule throughout: **the framework owns delivery guarantees; adapters only report what their broker or database can do natively**, and the framework fills each gap from the service's own database.

## Goals

| # | Goal | Where it is designed |
|---|---|---|
| G1 | Replace MediatR with the same mental model and a package-swap migration path | [Dispatcher and pipeline](/design/dispatcher-and-pipeline) |
| G2 | Two files per use case, no registration code, mistakes fail the build | [Source generator](/design/source-generator) |
| G3 | Near-zero cost per local dispatch; Native AOT and trimming | [Source generator](/design/source-generator), [dispatcher and pipeline](/design/dispatcher-and-pipeline) |
| G4 | Explicit caller identity for users, services, workloads, devices and AI agents; default-internal routes | [Caller identity and access](/design/caller-identity-and-access), [security](/design/security) |
| G5 | Reviewable exposure: a manifest of routes, access, bindings and schemas, gated in CI | [Manifest](/design/manifest) |
| G6 | Same delivery guarantees on every adapter. Built: in-memory, Azure Storage Queues and Azure Service Bus. Not built: Event Hubs, RabbitMQ, Kafka, SQS/SNS, Pub/Sub, Dapr, database queues | [Transport SPI](/design/transport-spi), [relay](/design/relay), [consumer host](/design/consumer-host) |
| G7 | Effectively-once processing: at-least-once delivery, every effect applied once | [Message store schema](/design/message-store-schema), [consumer host](/design/consumer-host) |
| G8 | Scale by configuration from T1 to T4 without changing feature code | [Relay](/design/relay), [admission control](/design/admission-control) |
| G9 | `net10.0` and `net11.0` with one public API | [Versioning and compatibility](/design/versioning-and-compatibility) |

## Non-goals

- **Exactly-once delivery.** No network system delivers exactly once. The design promises at-least-once delivery with deduplicated effects, and uses broker "exactly once" features only to save work.
- **Stream processing.** Windowed joins and aggregations belong in Flink or Kafka Streams.
- **Event sourcing.** The store holds outbox, inbox, receipts, saga state and quarantine, not an event stream. Integrate Marten or another event store.
- **Long-running workflows.** Sagas are short, synchronous state machines. Processes that run for days or need human steps use the Temporal, Durable Task or Dapr Workflow integrations ([ADR-004](#architecture-decision-records)).
- **Runtime plugins.** Handlers, behaviors, transports and stores are compile-time references. There is no assembly loading at runtime, which keeps Native AOT working.
- **Polyglot SDKs.** Non-.NET services interoperate through CloudEvents headers, raw JSON and the Dapr adapter, not through Sinew libraries in other languages.
- **A broker.** Sinew never stores messages for other services. The database-queue transport is a table in the producing or consuming service's own database.

## Non-functional requirements

| Quality | Target | Design lever |
|---|---|---|
| Availability | The local path adds no network dependency. Messaging depends only on the service's own store and broker; relay or consumer outages delay messages but never lose committed ones | Outbox in the business database; relay and consumers are restartable from durable state |
| Latency | Local dispatch ≤ 50 ns added. Durable p99, producer commit to consumer commit, healthy: ≤ 250 ms at T2; ≤ 1 s at T3 with CDC on PostgreSQL or Cosmos DB. SQL Server CDC adds 5–20 s | Straight-line generated pipelines; signal-driven relay; CDC at T3 |
| Throughput | Per scale tier; linear with partitions and instances | Sharded outbox, one lease per shard, key-parallel consumers, no global lock |
| Recovery | Single region: recovery point 0 for committed messages; relay and consumers resume within 1 minute. Multi-region: recovery point equals replication lag | Leases with fencing tokens; offset checkpoints and inbox rows in the handler's transaction |
| Compatibility | Every release reads the previous major version's messages; rolling upgrades without draining queues | Versioned envelope and store schema, independent of package versions |
| Security | No bound route without a declared access level; every access widening reviewed | Internal-by-default routes (built); SNW0101, the manifest diff gate and the startup manifest check (not built) |
| Operability | Every failure mode has a metric and a runbook entry | Failure analysis tables on each design page |
| Cost | No licence fee; infrastructure cost dominated by brokers and databases | CDC relay and offset checkpoints remove per-message writes at T3 |

Constraints: .NET 10 or later (contracts also on .NET Standard 2.0), a platform team of 3–4 engineers, and coexistence with MediatR during migration.

## Component map

The [component architecture diagram](/diagrams/01-component-architecture.html) shows every building block. In summary:

| Component | Runs | Responsibility | Design page |
|---|---|---|---|
| Source generator and analyzers | Build | Discover handlers; emit invokers, pipelines, DI registration, serializer metadata and the manifest; report SNW diagnostics | [Source generator](/design/source-generator) |
| Manifest tool and CI gate | CI, startup | Merge module manifests with host bindings; diff against the baseline; check at startup | [Manifest](/design/manifest) |
| Entry adapters | Runtime | Turn HTTP, broker, job and MCP input into a dispatch with a `CallerContext` | [Caller identity and access](/design/caller-identity-and-access) |
| Dispatcher core | Runtime | Run the fixed pipeline: telemetry, admission, access, rate limit, validation, resource authorization, behaviors, unit of work, handler | [Dispatcher and pipeline](/design/dispatcher-and-pipeline), [admission control](/design/admission-control) |
| Message store | Service database | Outbox, inbox, offset checkpoints, idempotency receipts, saga state, scheduled and parked messages, quarantine, leases, tenant catalog | [Message store schema](/design/message-store-schema) |
| Relay | Runtime (background) | Move committed outbox rows to the transport, by signal and sweeper or by CDC | [Relay](/design/relay) |
| Transport SPI and adapters | Runtime | Send, receive and settle; declare capabilities | [Transport SPI](/design/transport-spi), [envelope and codecs](/design/envelope-and-codecs) |
| Consumer host | Runtime (background) | Receive, validate envelope, dedupe, schedule by key, run the handler in a transaction, settle | [Consumer host](/design/consumer-host) |
| Sagas and scheduling | Runtime | Saga state machines; scheduled and recurring messages | [Sagas](/design/sagas), [scheduling](/design/scheduling) |

## Request path

A synchronous request, for example `POST /orders` with `PlaceOrder` ([diagram 2a](/diagrams/02a-request-transaction-sequence.html)):

1. **Entry adapter.** The generated endpoint for `MapCommand<PlaceOrder>` binds the body, builds a `CallerContext` (`User`, verified claims, tenant from the configured resolver, deadline from the request) and stores it on the scoped `ICallerContextAccessor`.
2. **Dispatcher.** The generated route for `PlaceOrder` runs the pipeline in fixed order: telemetry (skipped without listeners), admission (nesting depth and deadline), access guard (`Orders.Place`, callers `User`), validation, resource authorization, behaviors, before hooks, handler, after hooks and finally hooks. The adaptive limit, priority shedding and rate limit of the design are not built.
3. **Unit of work (partly built).** The application opens the store transaction and makes it current with `StoreTransactionAccessor.Use`, or uses the EF Core store, which joins `SaveChanges`. The `[Transactional]` unit of work that does this for you is not built. `PublishAsync` stages outbox rows in that transaction, and `.WithIdempotency()` on an HTTP route reserves the key.
4. **After commit.** The relay polls for committed rows. A signal wake-up and after-commit hooks are not built.
5. **Response.** The endpoint calls `TrySendAsync`, so shed, denied, invalid and conflict outcomes map to ProblemDetails without exceptions.

## Message path

A durable message, for example `OrderPlaced` from Orders to Inventory ([diagram 2b](/diagrams/02b-relay-consume-sequence.html), [lifecycle](/diagrams/04-message-lifecycle.html)):

1. **Staged.** `PublishAsync` serializes the payload once, assigns a UUIDv7 message ID, resolves route, topic, ordering key and shard, and adds an outbox row to the unit of work.
2. **Ready.** The business transaction commits; the row becomes visible.
3. **Relayed.** A shard worker holding the shard's lease claims rows in commit order, sends them and marks them sent under its fencing token. The relay polls; signal mode and CDC mode are not built.
4. **Delivered.** The transport adapter maps the envelope to broker headers and sends the stored payload bytes unchanged.
5. **Processed.** The consumer host resolves the contract from the allowlist before deserializing, checks the tenant, runs the keyed scheduler, opens a transaction, writes the dedupe record (inbox row or offset checkpoint), runs the handler and commits, then settles with the broker.
6. **Retried or quarantined.** Transient failures are retried under the failure policy; an ordered subscription holds the key in memory so later messages wait (a store-backed parked-key table is not built). Exhausted or invalid messages go to quarantine with a reason code.

## Cross-cutting invariants

These hold across every component. Each design page states the invariants it is responsible for.

- A message ID is assigned once at staging and never regenerated. A message ID never carries two different payloads.
- The outbox row, the business rows, the idempotency receipt and saga state commit in one transaction, or none of them do.
- A consumer's dedupe record commits in the same transaction as the handler's effects. When a store cannot do that, the route must declare its handler idempotent, and startup reports it.
- Durable messages never inherit a request deadline ([ADR-005](#architecture-decision-records)).
- Identity comes only from an entry adapter. Message content and headers never establish a caller.
- A stale worker (relay, consumer, scheduler) cannot apply work after losing its lease, because every write it makes is conditioned on its fencing token or generation.
- Nothing in the framework uses reflection, runtime code generation or `AsyncLocal`.

## Which parts are built

| Part | Status | Page |
|---|---|---|
| Dispatcher, pipeline, source generator | Built | [Dispatcher and pipeline](/design/dispatcher-and-pipeline), [source generator](/design/source-generator) |
| Admission | Nesting depth and deadline built; the rest not built | [Admission control](/design/admission-control) |
| Caller identity and access guard | Built except the decision cache, elevation and agent adapters | [Caller identity and access](/design/caller-identity-and-access) |
| Manifest | Route subset, `sinew manifest check` and `sinew explain` built; contracts, bindings and the startup check not built | [Manifest](/design/manifest) |
| Envelope, outbox, relay, consumer host, store | Built | [Envelope](/design/envelope-and-codecs), [relay](/design/relay), [consumer host](/design/consumer-host), [store schema](/design/message-store-schema) |
| Sagas | Lightweight sagas built | [Sagas](/design/sagas) |
| Security | Encryption and the deserialization allowlist built; signing, audit and tenant catalog not built | [Security](/design/security) |

## Reading order

| If you are... | Read |
|---|---|
| Reviewing the architecture | This page, [security](/design/security), [message store schema](/design/message-store-schema), [relay](/design/relay), [consumer host](/design/consumer-host), [manifest](/design/manifest) |
| Contributing to the core | [Source generator](/design/source-generator), [dispatcher and pipeline](/design/dispatcher-and-pipeline), [caller identity and access](/design/caller-identity-and-access), [admission control](/design/admission-control) |
| Writing a transport adapter | [Transport SPI](/design/transport-spi), [envelope and codecs](/design/envelope-and-codecs), [consumer host](/design/consumer-host), [testing strategy](/design/testing-strategy) |
| Writing a store adapter | [Message store schema](/design/message-store-schema), [relay](/design/relay), [multi-tenancy](/design/multi-tenancy), [testing strategy](/design/testing-strategy) |
| Planning upgrades | [Versioning and compatibility](/design/versioning-and-compatibility), [manifest](/design/manifest) |

Terms such as route, binding, caller context, relay, lease, fencing token, claim check and scale tier are defined in [concepts](/introduction/concepts).

## Architecture decision records

| ADR | Decision | Main consequence |
|---|---|---|
| ADR-001 | Compile-time source generation for dispatch: closed invokers, DI registration and per-route pipelines at build time; no reflection or runtime code generation | Mistakes surface at build time; plugins must be compile-time references; the team maintains an incremental generator across IDEs |
| ADR-002 | Build the governed core (generator, policy, outbox, dedupe, relay, sagas, Service Bus and Kafka adapters); integrate breadth through Dapr, Debezium, Temporal or Durable Task, and Orleans | Lower build cost; dependency on those projects' release cycles; exit ramp to adopting existing frameworks behind the transport SPI |
| ADR-003 | Duplicate handling is pluggable per consumer: inbox table, offset checkpoint with completed-offset set, or handler is idempotent; default set by scale tier | Kafka throughput without per-message rows; each strategy needs its own conformance and simulation tests |
| ADR-004 | Lightweight sagas in the framework; workflow engines for long processes | Saga handlers stay synchronous and testable; a clear rule decides when to move to a workflow engine |
| ADR-005 | Durable messages never inherit request deadlines; expiring messages declare `[Expires]` and go to quarantine when expired | No silent loss of business events |
| ADR-006 | Per-key lanes with order-preserving retries; native broker ordering when available, otherwise sharded publishing with leased shards | A slow or failing key never delays other keys; a poison message can block its key until an operator acts |

ADR-001 to ADR-006 are the early design decisions, kept in the historical architecture document. The decisions taken while building are the accepted records in the [ADR index](/adr/). Open questions are listed on each page.

## Related

- [Concepts](/introduction/concepts)
- [Choosing Sinew](/introduction/choosing)
- [Supported .NET versions](/introduction/target-frameworks)
- [Durability guide](/guide/durability/)
- [Security design](/design/security)
- [Testing strategy](/design/testing-strategy)
