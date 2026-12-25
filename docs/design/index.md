---
title: Technical design
description: "Overview of the Sinew technical design: goals, component map, request and message paths, invariants, and which parts are built."
type: design
area: introduction
verified: 5457b84
---

# Technical design

::: info Status
Built: the dispatcher and pipeline, the source generator, the access guard, the messaging core (envelope, outbox, relay, consumer host, inbox, sagas, scheduling, idempotency, quarantine, retention), the in-memory, Azure Storage Queues, Azure Service Bus, Azure Event Hubs and RabbitMQ transports, the PostgreSQL, EF Core (SQL Server and PostgreSQL) and Cosmos DB stores, the claim check, message-body encryption with the Azure Key Vault key provider, the Azure Functions trigger adapter and `Sinew.Testing`. Tested on .NET 10 and .NET 11. Verified against fakes, the emulators of Service Bus, Event Hubs, Cosmos DB and Storage, PostgreSQL and SQL Server in containers or LocalDB. Not verified: any real Azure service, Key Vault or broker. Not built: adaptive admission and rate limits, the manifest bindings, contracts and startup check, a change-data-capture relay, Kafka, SQS and Pub/Sub transports, the MCP and IoT adapters, the tenant catalog and every cloud outside Azure. Each design page has its own banner that says which of its sections are built. The authority on what exists is [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) and the code.
:::

This section is for framework contributors and for architects reviewing Sinew. The guide explains how to use each feature. These pages explain how it works: the data structures, algorithms, invariants, failure analysis and performance budget behind it.

These pages state the design. Part of it is built and part is not, and each page says which. The numbers in the targets table below are design targets, not measured results. Defaults and limits on the other pages come from the code. Measurements are in [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance) and name their machine.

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
| G4 | Explicit caller identity with six caller kinds (user, service, workload, system, agent, device); default-internal routes. The HTTP adapter creates user and service callers; the others have no adapter | [Caller identity and access](/design/caller-identity-and-access), [security](/design/security) |
| G5 | Reviewable exposure: a manifest of routes and their access, gated in CI. Bindings and schemas are not built | [Manifest](/design/manifest) |
| G6 | Same delivery guarantees on every adapter. Built: in-memory, Azure Storage Queues, Azure Service Bus, Azure Event Hubs and RabbitMQ. Not built: Kafka, SQS/SNS, Pub/Sub, Dapr, database queues | [Transport SPI](/design/transport-spi), [relay](/design/relay), [consumer host](/design/consumer-host) |
| G7 | Effectively-once processing: at-least-once delivery, every effect applied once | [Message store schema](/design/message-store-schema), [consumer host](/design/consumer-host) |
| G8 | Scale by configuration from T1 to T4 without changing feature code (design goal, not measured) | [Relay](/design/relay), [admission control](/design/admission-control) |
| G9 | `net10.0` and `net11.0` with one public API | [Versioning and compatibility](/design/versioning-and-compatibility) |

## Non-goals

- **Exactly-once delivery.** No network system delivers exactly once. The design promises at-least-once delivery with deduplicated effects, and uses broker "exactly once" features only to save work.
- **Stream processing.** Windowed joins and aggregations belong in Flink or Kafka Streams.
- **Event sourcing.** The store holds outbox, inbox, receipts, saga state and quarantine, not an event stream. Integrate Marten or another event store.
- **Long-running workflows.** Sagas are short, synchronous state machines. Processes that run for days or need human steps are meant for a workflow engine such as Temporal or Durable Task. No such integration is built ([ADR-004](#architecture-decision-records)).
- **Runtime plugins.** Handlers, behaviors, transports and stores are compile-time references. There is no assembly loading at runtime, which keeps Native AOT working.
- **Polyglot SDKs.** Non-.NET services interoperate through CloudEvents headers and JSON payloads, not through Sinew libraries in other languages.
- **A broker.** Sinew never stores messages for other services. The outbox and inbox are tables in a service's own database.

## Non-functional requirements

| Quality | Target (not measured) | Design lever |
|---|---|---|
| Availability | The local path adds no network dependency. Messaging depends only on the service's own store and broker; relay or consumer outages delay messages but never lose committed ones | Outbox in the business database; relay and consumers are restartable from durable state |
| Latency | Local dispatch adds at most 50 ns over a direct call (measured: met with no behaviors, not met with behaviors; see stages). Durable p99, producer commit to consumer commit, healthy: ≤ 250 ms at T2; ≤ 1 s at T3 with CDC | Straight-line generated pipelines; a polling relay (signal wake-up and CDC are not built) |
| Throughput | Per scale tier; linear with partitions and instances | Sharded outbox, one lease per shard, key-parallel consumers, no global lock |
| Recovery | Single region: recovery point 0 for committed messages; relay and consumers resume within 1 minute. Multi-region: recovery point equals replication lag | Leases with fencing tokens; inbox rows in the handler's transaction (offset checkpoints are not built) |
| Compatibility | Every release reads the previous major version's messages; rolling upgrades without draining queues | Versioned envelope and store schema, independent of package versions. No release has shipped past the 1.0 candidates, so this is untested across a major version |
| Security | No bound route without a declared access level; every access widening reviewed | Internal-by-default routes (built); SNW0101, the manifest diff gate and the startup manifest check (not built) |
| Operability | Every failure mode has a metric and a runbook entry | Failure analysis tables on each design page |
| Cost | No licence fee; infrastructure cost dominated by brokers and databases | The CDC relay and offset checkpoints are meant to remove per-message writes at T3; neither is built |

Constraints: .NET 10 or later (contracts also on .NET Standard 2.0), a platform team of 3–4 engineers, and coexistence with MediatR during migration.

## Component map

The diagram shows the run-time building blocks that exist in the code. The table after it adds the build-time and CI parts and links each design page.

![Component architecture: callers reach entry adapters, the dispatcher and its handlers; an integration event goes through the outbox and relay to a transport and into a consumer host, which delivers events to handlers; the message store, Key Vault, telemetry and a Functions adapter connect to those parts.](/diagrams/01-component-architecture.svg)

<DiagramInteractive name="01-component-architecture" />

**Reading the diagram.** Each box is a run-time component and the package that provides it. Read the top row from left to right for a request: callers, entry adapters, the dispatcher, the handlers. Then read the middle row from left to right for a message: the outbox and relay send it to the transport, and the consumer host receives it. Thick arrows are the main flows (request, `SendAsync`, pipeline); the other solid arrows are calls into a component or hand-offs to the transport; the dashed arrows (`event delivery`, `spans, metrics`) are calls that are not part of the main flow; the arrow labelled `unwrap keys` is key handling. The one thing to take away: the dispatcher is the only place that runs handlers, and messaging adds the outbox on the way out and the consumer host on the way in, both keeping their rows in the message store.

| Block | Responsibility | Package or project |
|---|---|---|
| Callers | An HTTP client or your own code. | Outside Sinew |
| Entry adapters | Turn an HTTP request or a MediatR-style call into a dispatch with a caller context. | `Sinew.AspNetCore`, `Sinew.Compat.MediatR` |
| Dispatcher | Runs the generated pipeline of a route: admission, access, validation, resource authorization, behaviors, hooks. | `Sinew` and the generated module of your project |
| Handlers | Your code for one message type. | Your project |
| Outbox and relay | The stager writes outbox rows in the current store transaction; the relay sends committed rows under a shard lease. | `Sinew.Messaging` |
| Transport | Sends and receives envelopes and declares what the broker does natively. | `Sinew.Transport.InMemory`, `Sinew.Transport.AzureServiceBus`, `Sinew.Transport.AzureStorageQueues`, `Sinew.Transport.AzureEventHubs`, `Sinew.Transport.RabbitMq` |
| Consumer host | Receives, validates, records the inbox row, runs the handler or saga, settles, quarantines. | `Sinew.Messaging` |
| Functions adapter | Runs the consumer pipeline once for a message that a Service Bus trigger delivers. | `Sinew.Transport.AzureFunctions` |
| Message store | Holds outbox, inbox, leases, receipts, saga state and quarantine, committed with your data. | `Sinew.Messaging` (in-memory), `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Store.CosmosDb` |
| Key Vault | Wraps the data keys that encrypt message payloads. | `Sinew.Messaging.KeyVault` |
| Claim-check store | Holds payloads that are too large for the broker. | `Sinew.Messaging` (the interface), `Sinew.ClaimCheck.AzureBlob` |
| Telemetry | The `Sinew` meter and activity source that the dispatcher, relay and consumer write to. | `Sinew`, `Sinew.Messaging` |


| Component | Runs | Responsibility | Design page |
|---|---|---|---|
| Source generator and analyzers | Build | Discover handlers; emit one route per message, DI registration and the route attributes the manifest tool reads; report SNW diagnostics. Serializer metadata and a manifest fragment are not built | [Source generator](/design/source-generator) |
| Manifest tool and CI gate | CI | Read the route attributes from the built assembly, write the manifest (`sinew manifest`) and compare it with the committed baseline (`sinew manifest check`). Host bindings and the startup check are not built | [Manifest](/design/manifest) |
| Entry adapters | Runtime | Turn HTTP input and MediatR-style calls into a dispatch with a `CallerContext`; broker input enters through the consumer host. Job and MCP adapters are not built | [Caller identity and access](/design/caller-identity-and-access) |
| Dispatcher core | Runtime | Run the fixed pipeline: telemetry, admission, access, validation, resource authorization, behaviors, hooks, handler. The rate limit stage and the unit of work are not built | [Dispatcher and pipeline](/design/dispatcher-and-pipeline), [admission control](/design/admission-control) |
| Message store | Service database | Outbox, inbox, idempotency receipts, saga state, scheduled messages, quarantine, leases. Offset checkpoints, parked messages and the tenant catalog are not built | [Message store schema](/design/message-store-schema) |
| Relay | Runtime (background) | Move committed outbox rows to the transport by polling under shard leases. Signal and CDC modes are not built | [Relay](/design/relay) |
| Transport SPI and adapters | Runtime | Send, receive and settle; declare capabilities | [Transport SPI](/design/transport-spi), [envelope and codecs](/design/envelope-and-codecs) |
| Consumer host | Runtime (background) | Receive, validate envelope, dedupe, order by key when asked, run the handler in a transaction, settle | [Consumer host](/design/consumer-host) |
| Sagas and scheduling | Runtime | Saga state machines; scheduled and recurring messages | [Sagas](/design/sagas), [scheduling](/design/scheduling) |

## Request path

A synchronous request, for example `POST /orders` with `PlaceOrder` in the Aspire shop. The diagram shows an idempotent route, where the executor opens the transaction.

![Sequence of one idempotent POST /orders: the endpoint claims a receipt, the dispatcher runs PlaceOrder, the handler inserts the order and stages OrderPlaced in the outbox, and the endpoint completes the receipt and commits once.](/diagrams/02a-request-transaction-sequence.svg)

<DiagramInteractive name="02a-request-transaction-sequence" />

**Reading the diagram.** Read it top to bottom. Each column is a participant; each arrow is one call or message, numbered to match the list below. Thick arrows are the main steps; the arrows that point back to the caller are results. The one thing to take away: the receipt, the order row and the outbox row (steps 2, 5, 6 and 8) are one store transaction, so a request that fails before step 8 leaves nothing behind, and the relay never sees the outbox row early.

1. **Client to Endpoint.** `POST /orders` with an `Idempotency-Key` header. Nothing is committed. A body that does not bind returns a problem response, and so does a missing key on a route that requires one.
2. **Endpoint to message store.** The idempotent executor begins a store transaction and claims the receipt for the key. The in-memory, PostgreSQL and EF Core stores keep receipts. Not committed yet. A repeat of a committed key and body runs the route's access check (`IAccessCheck`) and then returns the stored response with the header `Idempotent-Replayed: true`, so a caller whose access was withdrawn gets the denial; the remaining steps do not run; the same key with another body, or a key still running, returns 409.
3. **Endpoint to Dispatcher.** `SendAsync(PlaceOrder)` with the caller context. The transaction is current for the scope.
4. **Dispatcher to Handler.** Admission, access (policy `Orders.Place`, `User` callers) and validation run, then the handler. A denied, shed or invalid dispatch returns a problem: the executor declines, nothing commits and the key stays free.
5. **Handler to message store.** The handler inserts the order row on the transaction's connection.
6. **Handler to message store.** `PublishAsync(OrderPlaced)` stages an outbox row in the same transaction.
7. **Handler to Endpoint.** The `OrderReceipt` returns through the dispatcher.
8. **Endpoint to message store.** The executor completes the receipt with the response and commits. This is the atomic point: receipt, order and outbox row become visible together.
9. **Endpoint to Client.** `200` with the order ID. A retry of the same request now gets this stored response.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Client, Endpoint | Nothing | Key or body problem |
| 2 | Endpoint, store | Nothing yet | Duplicate in progress, key reused for another request |
| 3 to 4 | Endpoint, Dispatcher, Handler | Nothing yet | Denied, shed, invalid |
| 5 to 6 | Handler, store | Nothing yet | Database error: roll back |
| 8 | Endpoint, store | Receipt, order, outbox row | Commit failure: nothing applies |

The steps in more general terms:

1. **Entry adapter.** The generated endpoint for `MapCommand<PlaceOrder>` binds the body, builds a `CallerContext` (`User` or `Service`, verified claims, deadline from the request; the adapter sets no tenant) and stores it on the scoped `ICallerContextAccessor`.
2. **Dispatcher.** The generated route for `PlaceOrder` runs the pipeline in fixed order: telemetry (skipped without listeners), admission (nesting depth and deadline), access guard (`Orders.Place`, callers `User`), validation, resource authorization, behaviors, before hooks, handler, after hooks and finally hooks. The adaptive limit, priority shedding and rate limit of the design are not built.
3. **Unit of work (partly built).** The application opens the store transaction and makes it current with `StoreTransactionAccessor.Use`, or uses the EF Core store, which joins `SaveChanges`. The `[Transactional]` unit of work that does this for you is not built. `PublishAsync` stages outbox rows in that transaction, and `.WithIdempotency()` on an HTTP route reserves the key.
4. **After commit.** The relay polls for committed rows. A signal wake-up is not built.
5. **Response.** The endpoint calls `TrySendAsync`, so shed, denied, invalid and conflict outcomes map to ProblemDetails without exceptions.

## Message path

A durable message, for example `OrderPlaced` from Orders to the saga in the notifications service. Three diagrams show it: the relay, the consumer and the states a message passes through.

![Sequence of one relay cycle: the relay acquires a shard lease, claims due outbox rows, sends them to the transport, then marks them sent under the fencing token, or releases them when the send fails.](/diagrams/02b-relay-consume-sequence.svg)

<DiagramInteractive name="02b-relay-consume-sequence" />

**Reading the diagram.** Read it top to bottom. The relay talks to two things only: the message store, which holds the outbox rows and the leases, and the transport. Steps 1 to 4 are the success path. Step 5 is the failure path and replaces step 4. The one thing to take away: the relay sends before it marks, so a crash between step 3 and step 4 sends the row again with the same message ID, which is why delivery is at least once.

1. **Relay to message store.** Acquires or renews the lease of the shard and gets its fencing token.
2. **Relay to message store.** Claims due rows of the shard in sequence order, which is commit order.
3. **Relay to Transport.** Sends the rows as a batch per destination. The payload is the stored bytes, unchanged, with the original message ID.
4. **Relay to message store.** Marks the accepted rows sent, conditioned on the fencing token. If fewer rows are marked than asked, another relay took the lease and this one drops it.
5. **Relay to message store (on failure).** Releases the rows the broker did not accept, counts the attempt and stores a short failure description. The shard backs off with jitter before its next cycle.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Relay, store | The lease | Lease held by another relay: the shard is skipped |
| 2 | Relay, store | The claim | Store outage: the cycle fails and retries after a backoff |
| 3 | Relay, transport | Nothing in Sinew | Broker refuses or times out: step 5 |
| 4 | Relay, store | Rows marked sent | Lease lost: rows stay for the new owner |
| 5 | Relay, store | Rows released, attempt counted | Store outage: the claim lapses and the rows are claimed again |

![Sequence of one delivery: the transport delivers an envelope, the consumer records an inbox row, runs the handler, commits and completes; a refused message is quarantined when quarantine is on and settled as retry later or reject.](/diagrams/02c-consume-sequence.svg)

<DiagramInteractive name="02c-consume-sequence" />

**Reading the diagram.** Read it top to bottom. Steps 1 to 6 are the success path. Steps 7 and 8 are the failure path and replace step 6. The one thing to take away: the inbox row, the handler's writes and the follow-up messages it stages commit together at step 5, so a redelivered message finds the inbox row at step 2 and the handler does not run again.

1. **Transport to Consumer.** Delivers the envelope. Delivery is at least once.
2. **Consumer to message store.** Begins a transaction and records the inbox row for this consumer and message ID. A duplicate with the same payload skips steps 3 to 5; the same ID with another payload is refused as `IdConflict`.
3. **Consumer to Handler.** Runs the handler with the transaction, on the first delivery only.
4. **Handler to message store.** Writes its effects and stages follow-up messages in the same transaction.
5. **Consumer to message store.** Commits the inbox row, the effects and the staged rows. This is the atomic point.
6. **Consumer to Transport.** Settles the message as `Complete`.
7. **Consumer to message store (refused message).** Writes the quarantine row, when the subscription has `QuarantineRejected` on.
8. **Consumer to Transport (refused or failed message).** Settles as `RetryLater` with a delay, or as `Reject` with a reason code.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Transport | Nothing | Envelope unreadable, contract unknown, payload undecodable: steps 7 and 8 |
| 2 | Consumer, store | Nothing yet | Store outage: the broker redelivers |
| 3 to 4 | Handler, store | Nothing yet | Handler throws: the failure policy picks step 8 |
| 5 | Consumer, store | Inbox row, effects, staged rows | Commit failure: nothing applies |
| 6 | Consumer, transport | Broker settlement | Lock lost: the broker redelivers and the inbox row makes it a no-op |
| 7 to 8 | Consumer, store, transport | Quarantine row | A failure here is not swallowed, so the broker redelivers |

![State diagram of a message: staged, claimed, sent, received, handled on the normal path; released after a failed send; retry later after a failed handler; quarantined after a reject, then replayed or discarded.](/diagrams/04-message-lifecycle.svg)

<DiagramInteractive name="04-message-lifecycle" />

**Reading the diagram.** Read the top row from left to right for the normal path: the first three states belong to the outbox row in the sender's store, the last two to the consumer. The arrows between states carry no label on the picture; the tables below name the trigger of each. The states below the top row are the exits: released and retry later lead back to the normal path, quarantined leads to replayed or discarded. Each state has its name on the picture, and the success and failure states also use a different style, so colour is not the only cue. The one thing to take away: only an inbox row committed with the handler's effects makes a message handled, and a refused message is never dropped silently; it is quarantined with a reason code when quarantine is on.

| State | Meaning | Entered when | Left when |
|---|---|---|---|
| Staged | An outbox row exists (status 0) and gets its sequence at commit. | `PublishAsync`, `ConsumeContext.StageAsync` or a saga stages it and the transaction commits. | The relay claims it once it is due. |
| Claimed | A relay holds the row under a shard lease and a fencing token. | `ClaimOutboxAsync` returns it. | It is marked sent, released, or its claim expires and it is claimed again. |
| Sent | The broker accepted the row (status 1). The row stays until retention removes it. | `MarkSentAsync` under the fence. | End of the sender's part. |
| Released | The row is claimable again, with the attempt counted. | The send failed. | The next claim, after the shard's backoff. |
| Received | The consumer holds the envelope. | The transport delivers it. | The handler commits, the consumer asks for a retry, or the consumer rejects it. |
| Handled | The inbox row and the handler's effects are committed. | Step 5 of the consume sequence, then `Complete`. A duplicate is also completed, without running the handler. | End of the message's path. |
| Retry later | The consumer asked for redelivery after a delay. | The handler or a hook threw and the failure policy chose `RetryLater`. | The message is delivered again (in the same process on an ordered subscription). |
| Quarantined | A row with status `Active` and a reason code exists in the store. | The consumer rejected the message and `QuarantineRejected` is on. | An operator replays or discards it. |
| Replayed | The message was handled on replay. | `QuarantineService.ReplayAsync` ran the consumer and it completed. | End. |
| Discarded | An operator closed the record without handling it. | `QuarantineService.DiscardAsync`. | End. |

| Transition | Trigger | Effect |
|---|---|---|
| Staged to Claimed | A relay cycle finds a due row | Claim owner, fence and claim time are stored |
| Claimed to Sent | The transport accepted the batch | Row marked sent, in the call that checks the fence |
| Claimed to Released | The send failed | Row released, `attempts` counted, failure stored |
| Released to Claimed | The backoff passed | Claimed again, sent with the same message ID |
| Sent to Received | The transport delivers | The consumer starts the delivery |
| Received to Handled | The handler commits | Inbox row, effects and staged rows commit, then `Complete` |
| Received to Retry later | The failure policy says retry | `RetryLater` with a delay |
| Retry later to Received | Redelivery | The delivery count grows |
| Received to Quarantined | Reject, for example `RetriesExhausted`, `UnknownContract` or `DecodeFailed` | Quarantine row written, then `Reject` |
| Quarantined to Replayed | An operator replays | The consumer handles the stored message |
| Quarantined to Discarded | An operator discards | Record closed with the actor and a note |

The steps in more general terms:

1. **Staged.** `PublishAsync` serializes the payload once, assigns a UUIDv7 message ID, resolves route, topic, ordering key and shard, and adds an outbox row to the unit of work.
2. **Ready.** The business transaction commits; the row becomes visible.
3. **Relayed.** A shard worker holding the shard's lease claims rows in commit order, sends them and marks them sent under its fencing token. The relay polls; signal mode and CDC mode are not built.
4. **Delivered.** The transport adapter maps the envelope to broker headers and sends the stored payload bytes unchanged.
5. **Processed.** The consumer host resolves the contract from the allowlist before deserializing, opens a transaction, writes the inbox row, runs the handler and commits, then settles with the broker. A subscription with `OrderedByKey` first queues the message in a lane per tenant and key. The tenant is read from the envelope; no tenant catalog check is built. Offset checkpoints are not built.
6. **Retried or quarantined.** Transient failures are retried under the failure policy; an ordered subscription holds the key in memory so later messages wait (a store-backed parked-key table is not built). Exhausted or invalid messages go to quarantine with a reason code.

## Cross-cutting invariants

These hold across every component. Each design page states the invariants it is responsible for.

- A message ID is assigned once at staging and never regenerated. A message ID never carries two different payloads.
- The outbox row, the business rows, the idempotency receipt and saga state commit in one transaction, or none of them do.
- A consumer's dedupe record commits in the same transaction as the handler's effects. A consumer can instead use `MessageConsumer.HandlerIsIdempotent`, which keeps no record and runs the handler on every delivery; startup does not check that the handler is safe to repeat.
- Durable messages never inherit a request deadline ([ADR-005](#architecture-decision-records)). A message that should expire sets `StageOptions.ExpiresIn`.
- Identity comes only from an entry adapter. Message content and headers never establish a caller.
- A stale worker (relay, consumer, scheduler) cannot apply work after losing its lease, because every write it makes is conditioned on its fencing token or generation.
- The dispatch path uses no reflection, runtime code generation or `AsyncLocal`. Messaging reads `[Message]` and `[BusinessKey]` by reflection once at registration, and reads a business key property with `PropertyInfo.GetValue` for each staged message that has one.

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
| ADR-005 | Durable messages never inherit request deadlines; an expired message is rejected as `Expired` and quarantined when quarantine is on (the ADR names an `[Expires]` attribute; the built option is `StageOptions.ExpiresIn`) | No silent loss of business events |
| ADR-006 | Per-key lanes with order-preserving retries; native broker ordering when available, otherwise sharded publishing with leased shards | A slow or failing key never delays other keys; a poison message can block its key until an operator acts |

ADR-001 to ADR-006 are the early design decisions, kept in the historical architecture document. Parts of them are not built: the Kafka adapter, the Dapr, Debezium, Temporal and Durable Task integrations, offset-checkpoint duplicate handling and the `[Expires]` attribute. The decisions taken while building are the accepted records in the [ADR index](/adr/). Open questions are listed on each page.

## Related

- [Concepts](/introduction/concepts)
- [Choosing Sinew](/introduction/choosing)
- [Supported .NET versions](/introduction/target-frameworks)
- [Durability guide](/guide/durability/)
- [Security design](/design/security)
- [Testing strategy](/design/testing-strategy)
- [Configuration design](/design/configuration) (not built)
- [HTTP adapter design](/design/http-adapter) (not built)
- [Workflow integration design](/design/workflows) (not built)
