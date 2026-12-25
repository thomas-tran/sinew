---
title: Testing strategy design
description: "How Sinew is tested: the built unit, property, conformance and sample tests, and the simulation, scale, chaos and certification parts of the plan that are not built."
type: design
area: operations
verified: 5457b84
---

# Testing strategy design

::: info Status
Built: unit and component tests on `net10.0` and `net11.0`, generator and analyzer tests, CsCheck property tests with fixed seeds, allocation gates, the `Sinew.Testing.Conformance` kit (transport cases CK-T01 to CK-T06 and store cases, with opt-in receipt, recurring, quarantine and retention kits), Docker-based PostgreSQL, SQL Server, Azurite, Cosmos DB, Event Hubs and Service Bus emulator runs, Native AOT publish of the samples, and benchmarks in `benchmarks/Sinew.Benchmarks`. Tested on .NET 10 and .NET 11. Not built: deterministic simulation, the scale suite, chaos tests, certification reports, mutation testing, the `ITransportFixture` and `IStoreFixture` interfaces, and conformance cases for Kafka, MQTT and DynamoDB. The transport kit is a skeleton: ordering under failure, lease renewal, scale-out, outage and hostile ingress cases are not covered by it. Those sections are marked below. The current results are in [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).
:::

Sinew makes strong claims: no committed message is lost, no effect is applied twice, per-key order holds across retries, and behaviour is the same on every transport and store. Rebalances belong to a design that is not built (see [consumer host](/design/consumer-host)). This page records how the framework is tested to back those claims, and the plan for the parts that are not yet built: the test pyramid, the conformance kit, deterministic simulation, property-based tests, the scale and chaos suites, the .NET 10 and .NET 11 matrix, and Native AOT checks. Testing for feature developers (`Sinew.Testing`) is in [testing](/guide/testing).

## Responsibilities

- Prove the framework's invariants under faults, not only on the happy path.
- Define the conformance kit that every transport and store adapter must pass to be called pluggable.
- Reproduce any concurrency failure exactly from a seed (not built; the property tests use fixed seeds).
- Validate the performance and scale targets with published, reproducible results (the scale suite is not built; benchmarks are in `benchmarks/Sinew.Benchmarks`).
- Keep both target frameworks and Native AOT green on every pull request.

## Non-goals

- Testing broker or database products themselves. The kit tests the adapter's use of them.
- Formal verification. TLA+ models of the lease and watermark protocols are an option (see Open questions), not a commitment.

## Context

The suites map to delivery stages: unit, generator and benchmark gates from stage 1; policy tests from stage 2; the conformance kit, fault suite and simulation from stage 3; adapter certification in stage 4; the scale suite in stage 5 (architecture section 17).

## What is built

| Layer | What exists | Where |
|---|---|---|
| Unit and component | Pipeline, messaging core, hosting, lifecycle, ordering, batching, scheduling, idempotency, encryption and wire-profile tests; test host with the in-memory transport and store | `tests/Sinew.Tests`, `tests/Sinew.Messaging.Tests`, `tests/Sinew.Testing.Tests` |
| Generator and analyzer | Snapshot and incremental-cache tests, analyzer and code-fix tests | `tests/Sinew.Generators.Tests`, `tests/Sinew.Analyzers.Tests` |
| Property-based | CsCheck with fixed seeds: access and validation gating the handler, batch atomicity, ordering per key under random failure, relay first-delivery order and one shard per key under send faults, payload encryption, cron against a brute-force oracle | `tests/Sinew.Messaging.Tests`, `tests/Sinew.Tests` |
| Allocation gates | Fail when the local dispatch path allocates | `tests/Sinew.Tests` |
| Conformance kit | `TransportConformanceTests` (CK-T01 to CK-T06) and `StoreConformanceTests`, plus opt-in `ReceiptStoreConformanceTests`, `RecurringStoreConformanceTests`, `QuarantineStoreConformanceTests`, `OutboxQuarantineStoreConformanceTests` and `RetentionStoreConformanceTests`. An adapter derives a test class and supplies a factory | `src/Sinew.Testing.Conformance` |
| Adapter tests | In-memory, Azure Storage Queues (Azurite), Azure Service Bus (fake client, and the emulator in the scheduled and on-demand `emulator.yml` workflow), Azure Functions, PostgreSQL and EF Core (PostgreSQL and SQL Server) | `tests/Sinew.Transport.*.Tests`, `tests/Sinew.Store.*.Tests` |
| Samples and docs | Sample end-to-end tests, compiled documentation samples | `tests/DocSamples.Tests`, `tests/AspireShop.Tests`, `docs/scripts/check-samples.mjs` |
| Native AOT | The core samples are published with Native AOT in CI | `.github/workflows/ci.yml` |
| Benchmarks | BenchmarkDotNet suite with a MediatR comparison | `benchmarks/Sinew.Benchmarks` |

Both `net10.0` and `net11.0` run the same tests. CI runs on Linux and Windows. Several opt-in suites need Docker and, for SQL Server and the Service Bus emulator, an explicit licence acceptance variable (`SINEW_ACCEPT_MSSQL_EULA`, `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA`). Not verified: any real cloud service.

### Built transport cases

`TransportConformanceTests` has these cases. The IDs reuse the first numbers of the plan below with the meanings given here, and the kit is a skeleton: ordering under failure, lease renewal, scale-out, outage and hostile ingress are not covered.

| ID | Case |
|---|---|
| CK-T01 | Envelope round trip keeps attributes and payload bytes |
| CK-T02 | A batch is accepted whole and delivered in order |
| CK-T03 | A message at the declared size limit, less a header reserve, is delivered |
| CK-T04 | Complete, retry later (not before the delay), reject and deferred settle as asked; settlement details do not change the outcome |
| CK-T05 | A failure before settlement redelivers with a higher delivery count |
| CK-T06 | An ordered subscription is refused with `NotSupportedException` or delivers in send order |

### Built store cases

`StoreConformanceTests` covers: outbox atomicity (CK-S01), claims by shard, due time and concurrent claimers, and stale fences (CK-S02), claim expiry and resend (CK-S03), adopting rows under a newer fence (CK-S04), the inbox (CK-S05, CK-S06, CK-S22, CK-S23), saga insert, update and concurrent update conflicts (CK-S09), saga tombstones until purge (CK-S10), cancelling a staged message (CK-S11), lease lifecycle and fencing tokens (CK-S18), commit-order claims (CK-S19), string message IDs (CK-S20), ID uniqueness within a tenant (CK-S21), and settling a claimed row touching only that row, across tenants and shards (CK-S24, CK-S25). Offset checkpoints, tenant isolation (CK-S13), retention (CK-S14), CDC, transaction limits and bulk dedupe (CK-S17) are not covered. The receipt, recurring, quarantine and retention kits are separate opt-in classes.

## Design: the full test plan

::: warning Not built
The sections below are the target plan. Case numbers, fixture interfaces, seed counts, throughput criteria, environment names and configuration variables (`SIM_SEEDS`, `CONFORMANCE_REAL_CLOUD`, `BENCH_PROFILE`) are design intent and were not verified against the code. The throughput figures are design targets, not measurements. Where this plan and the section "What is built" differ, the built section and the code are right.
:::

### Data structures and contracts

#### Test pyramid

| Layer | What it covers | Runs | Typical duration |
|---|---|---|---|
| Unit | Algorithms (offset tracker, scheduler, limiter, cron), pipeline stages, error policies | Every PR | Seconds |
| Generator and analyzer | Snapshot of generated code; incremental caching; every SNW diagnostic and code fix | Every PR, under both SDKs | Minutes |
| Property-based | Algebraic properties of core data structures and codecs | Every PR (short), nightly (long) | Minutes |
| Component | Test host with in-memory transport and store, real pipeline | Every PR | Minutes |
| Conformance kit | Each adapter against a real broker or database (container or emulator) | Every PR for changed adapters; nightly for all, including real cloud services | 10–30 min per adapter |
| Deterministic simulation | Relay, consumer, saga and scheduler state machines under injected faults | Every PR (1,000 seeds), nightly (1,000,000 seeds) | Minutes / hours |
| End-to-end | Checkout slice (Orders, Inventory, Payments, saga) with Aspire | Nightly | 30 min |
| Benchmarks | Local dispatch and durable path micro-benchmarks | Every PR (smoke), nightly (full, pinned hardware) | Minutes / hours |
| Scale suite | Tier throughput, overload, hot keys, failover | Weekly and per release (stage 5 onward) | Hours |
| Chaos | Faults on a running staging deployment | Weekly | Hours |
| AOT | Native AOT publish and smoke run of sample apps | Every PR | Minutes |

#### Conformance kit packaging

The kit ships as a test library, `Sinew.Testing.Conformance`. The built kit is a set of abstract test classes: an adapter derives one and implements a factory method. The fixture interfaces below are the design, not the code, and there is no fault injection, no "not applicable" reporting and no certification report:

```csharp
public interface ITransportFixture : IAsyncDisposable
{
    ValueTask<ITransport> CreateTransportAsync(string name, CancellationToken ct);
    ValueTask InjectFaultAsync(TransportFault fault, CancellationToken ct);   // e.g. broker unavailable, block lease renewal
}

public interface IStoreFixture : IAsyncDisposable
{
    ValueTask<IStoreUnderTest> CreateStoreAsync(string tenantId, CancellationToken ct);
    ValueTask InjectFaultAsync(StoreFault fault, CancellationToken ct);       // e.g. fail commit, kill connection
}
```

Each case declares the capabilities it needs; cases whose capability the adapter does not declare are reported as "not applicable", never as passed. The kit publishes a certification report per adapter and target framework.

#### Conformance kit: transport cases

The plan's case numbers differ from the built cases listed above for CK-T03, CK-T04 and CK-T06.

| ID | Case | Applies when |
|---|---|---|
| CK-T01 | Envelope round trip: CloudEvents attributes, extensions, `traceparent`, payload bytes unchanged | Always |
| CK-T02 | Batch send and batch consume, including a batch at the size limit | Always |
| CK-T03 | Message at `MaxMessageBytes` succeeds; above it goes through claim check | Always |
| CK-T04 | `Complete`, `RetryLater` (not before the delay), `Reject` (native DLQ or quarantine mirror) | Always |
| CK-T05 | Consumer killed before settle: redelivered with the same ID and higher delivery count | Always |
| CK-T06 | Handler running 3× the lease completes without redelivery | `LeaseRenewal` |
| CK-T07 | Renewal blocked: handler cancelled, redelivered, one effect | `LeaseRenewal` |
| CK-T08 | 10,000 messages over 1,000 keys with key-parallel consumers: no per-key inversion | Ordering advertised or sharded |
| CK-T09 | Ordering under retry and parking | Ordered routes |
| CK-T10 | Scale out and in during traffic: drain handoff, late commit fenced, no inversion, no duplicate effect | Always |
| CK-T11 | Duplicate send within the window delivered once | `NativeDeduplication` |
| CK-T12 | Delay accuracy; delay above `MaxDelay` held in the store | `NativeDelayedDelivery` |
| CK-T13 | Topic routing and wildcard filtering (broker-side or consumer-side) | Topic routes |
| CK-T14 | Broadcast reaches every live instance; at most once (a broadcast type with no handler fails the build, SNW0003) | Broadcast |
| CK-T15 | Restart resumes from watermark and skips completed offsets | `Offset` |
| CK-T16 | Slow handler: memory bounded, receive paused, nothing lost | Always |
| CK-T17 | Graceful shutdown drains within the timeout | Always |
| CK-T18 | Broker down for 60 s: relay backs off and recovers with no loss | Always |
| CK-T19 | Hostile ingress: oversized, deep, unknown type, missing attributes, forged tenant | Always |
| CK-T20 | CloudEvents binding readable and writable by a non-.NET client | Always |
| CK-T21 | Every declared capability is probed and holds | Always |
| CK-T22 | Replay and redrive require authorization | Always |
| CK-T23 | Provisioning matches the plan; export matches; verification fails on mismatch | Always |

#### Conformance kit: store cases

The plan's CK-S10 (unknown state members preserved), CK-S02 and CK-S19 differ from the built cases of the same number.

| ID | Case | Applies when |
|---|---|---|
| CK-S01 | Outbox rows commit atomically with business writes; rollback leaves nothing | Always |
| CK-S02 | Concurrent claimers never claim the same row; a stale fence cannot mark or adopt | Signal relay |
| CK-S03 | Relay killed after send, before mark: resent with the same ID | Always |
| CK-S04 | Lease expiry: new owner adopts rows with older fences | Signal relay |
| CK-S05 | Concurrent duplicate deliveries: inbox insert-if-absent yields one effect | Inbox |
| CK-S06 | Same ID with a different payload: quarantined as `IdConflict` | Inbox, business key |
| CK-S07 | Offset checkpoint merges are monotone under concurrent transactions; restart is exact | Offset checkpoint |
| CK-S08 | Concurrent duplicate API commands: one execution, the second waits and gets the receipt; different payload returns 409 | Idempotency store |
| CK-S09 | Saga timeout and reply concurrently: one commits, the other retries on new state; unique start | Saga store |
| CK-S10 | Saga tombstone retained and reachable by late messages; unknown state members preserved | Saga store |
| CK-S11 | Scheduled message and its cancellation commit with business data; cancel racing promotion | Always |
| CK-S12 | Quarantine add, browse by route, reason and tenant, replay and discard, all audited | Always |
| CK-S13 | Cross-tenant leakage: tenant A cannot read, update, dedupe against or claim tenant B's rows, with and without RLS | Always |
| CK-S14 | Retention cleanup (partition drop or TTL) never removes ready, parked or unexpired rows | Always |
| CK-S15 | CDC: commit order preserved, checkpoint resume, reader failover | CDC supported |
| CK-S16 | Transaction limits (Cosmos DB 100 operations and 2 MB; DynamoDB 100 items and 4 MB) enforced with a clear error | NoSQL stores |
| CK-S17 | Bulk dedupe for batches: one transaction, duplicates inside and across batches detected | Always |
| CK-S18 | Lease store: acquire, renew, release; fencing token strictly increasing; expiry respected | Always |

### Algorithms

#### Deterministic simulation

The simulator runs real framework components (relay, consumer host, keyed scheduler, saga runtime, scheduler, lease logic) against simulated time, network, broker and store, on a single thread, with every source of nondeterminism drawn from one seeded random generator.

1. **Virtual time.** All components take `TimeProvider`; the simulator's provider only advances when every simulated task is blocked on time.
2. **Seeded scheduling.** A custom `TaskScheduler` and `SynchronizationContext` run continuations one at a time, choosing the next ready continuation with the seeded generator. This explores interleavings that thread scheduling would rarely produce.
3. **Simulated environment.** A simulated broker implements the SPI with configurable semantics (per-message settlement, offsets, share groups) and a simulated store implements the store SPI with read-committed semantics, row locks, `SKIP LOCKED` and unique indexes, modelled after PostgreSQL. The conformance kit covers the gap between this model and real databases.
4. **Fault injection** at named points, chosen by the seed:
   - crash a node at any `await` (between claim, send and mark; before commit; after commit and before settle);
   - pause a node past its lease TTL (models a GC pause or VM freeze);
   - fail a transaction or cause a serialization failure;
   - duplicate, delay or reorder deliveries where the simulated transport's capabilities allow;
   - make the broker unavailable for a period; return partial batch failures;
   - trigger rebalances, scale-out and scale-in;
   - skew a node's clock up to `Clock:MaxSkew`.
5. **Invariants**, checked after every step against an effect ledger that records every committed handler effect:
   - every committed outbox message is eventually delivered once the broker is reachable (no loss);
   - no handler effect is recorded twice for one (consumer, message ID) or business key;
   - per key, first deliveries follow staging order, and handler commits follow receive order;
   - no write succeeds with a fencing token lower than the resource's current token;
   - the persisted offset checkpoint never covers an uncommitted offset and never loses a committed one;
   - a saga instance's version only increases, and it is never in two states;
   - no scheduled message is delivered before `due − MaxSkew`, and a cancellation committed before send always wins;
   - no effect is recorded for a tenant other than the message's tenant.
6. **Replay and shrinking.** A failing seed replays exactly. The simulator then shrinks the fault schedule (removes faults one at a time while the failure persists) and prints a minimal trace.

#### Property-based tests

| Subject | Property |
|---|---|
| Offset tracker | For any completion order, `W` equals the length of the longest completed prefix |
| Checkpoint merge | Merges are commutative and monotone; replaying merges in any order gives the same final state |
| Completed-set encoding | Encode then decode is the identity; size grows with the number of ranges, not offsets |
| Keyed scheduler | Per-key execution order equals enqueue order under random failures and parking |
| Weighted fair queueing | Over any window, each backlogged tenant's share differs from `w / Σw` by at most one message's cost |
| Gradient limiter | Limit stays within bounds, shrinks when latency exceeds tolerance, recovers at baseline |
| Cron | Occurrences match the expression, are strictly increasing, and DST rules hold |
| Envelope mapping | CloudEvents headers round-trip through every adapter's mapping |
| Codecs | Serialize then deserialize is the identity for generated message types |
| Schema compatibility | If the checker accepts a change, the old reader reads the new writer's output and vice versa as declared |
| Shard hash | Stable across processes, platforms and target frameworks |
| Backoff | Delays stay within configured bounds with jitter |

Property tests use a .NET property-based testing library with fixed seeds in CI and random seeds nightly; failing seeds are recorded as regression cases.

#### Scale suite

Run from stage 5 on pinned hardware, SDK, runtime and GC settings, with telemetry on and off. Results are published raw.

| Scenario | Pass criterion (target) |
|---|---|
| T2 signal relay, one instance, batch 100 | ≥ 5,000 msg/s sustained; p99 commit to consumer commit ≤ 250 ms |
| T3 CDC relay | ≥ 50,000 msg/s per database shard |
| T3 Kafka consumer, offset checkpoint, batch 500 | ≥ 50,000 msg/s per instance, simple handler |
| Overload at 3× capacity | `Critical` p99 within 2× of normal; `BestEffort` shed first |
| Hot-key skew (one SKU at 50× traffic) | No false out-of-stock; other keys' p99 within target |
| Multi-tenant fairness | Small tenants' p99 unaffected by one tenant at 10× its share |
| Region failover | Traffic moves within the agreed recovery time; recovery point equals measured replication lag; 0 duplicate effects after recovery |
| Fault suite under load | 0 lost committed messages, 0 duplicate transactional effects, 0 unauthorized handler calls |

The load harness drives the checkout slice and records producer commit and consumer commit timestamps per message to compute end-to-end latency.

#### Chaos tests

On a staging deployment of the checkout slice, with steady-state checks before, during and after each experiment:

- kill the relay shard owner, the CDC reader, and consumer instances mid-batch;
- partition the network between services and the broker or database (proxy-injected latency, drops and resets);
- broker failover: Kafka broker restart, RabbitMQ node loss, Service Bus geo failover;
- database failover, including PostgreSQL primary failover with logical replication slots;
- key-service throttling and outages;
- clock skew on one node.

A reconciliation job checks business invariants after each experiment: every placed order is confirmed or cancelled, stock reservations match orders, every authorized payment is captured or voided.

#### Target framework matrix

| Check | `net10.0` | `net11.0` | Notes |
|---|---|---|---|
| Unit, component, property, simulation | Yes | Yes | Same tests, both targets |
| Conformance kit | Yes | Yes | Every adapter, both targets |
| Generator and analyzers | .NET 10 SDK | .NET 11 SDK | One generator assembly built against the .NET 10 SDK's Roslyn; also loaded in Visual Studio 2026 |
| Public API analyzer | Yes | Yes | API identical on both |
| Validation adapter | Experimental API (ASP0029) | Stable API | Same validator tests pass on both |
| Closed-hierarchy contracts | Generated polymorphism configuration | System.Text.Json closed hierarchies and unions | Same wire format asserted by golden files |
| Benchmarks | Yes | Yes | Reported per target |
| Native AOT | Yes | Yes | See below |

`Sinew.Abstractions` is also compiled for `netstandard2.0` and tested from a `netstandard2.0` consumer that serializes and deserializes contracts, so older services can share them. Operating systems: Linux x64 and Windows x64 for everything; Linux ARM64 for AOT and the IoT gateway sample.

#### Native AOT tests

1. Sample apps (Orders API, Inventory consumer, an IoT gateway with SQLite and durable-local transport) are published with `PublishAot=true` on both targets.
2. Trimming and AOT warnings (IL2xxx, IL3xxx) are errors for framework packages; every package sets `IsAotCompatible`.
3. The native binaries run a smoke suite: HTTP command, query, outbox to Kafka and PostgreSQL in containers, consume, saga step, scheduled message.
4. Start-up time, working set and binary size are recorded per target; the gate is set from the stage 1 baseline and regressions over 10% fail the build.

#### Generator and analyzer tests

- Snapshot tests of generated invokers, pipelines, DI registration and manifest for a corpus of sample projects.
- Incremental-generator tests assert that unrelated edits do not re-run expensive pipeline steps (cached outputs).
- Every analyzer ID (SNW0001 to SNW0601) has positive and negative tests and code-fix tests.

#### Environments

| Dependency | Per-PR environment | Nightly |
|---|---|---|
| PostgreSQL, SQL Server, MongoDB, SQLite | Containers | Plus managed cloud instances |
| Kafka, RabbitMQ (and an MQTT broker once that adapter ships) | Containers | Plus managed services (MSK, Confluent, Amazon MQ) |
| Azure Service Bus | Emulator (256 KB cap, no Entra ID) | Real Service Bus, for claim check, identity and sessions |
| Cosmos DB, Event Hubs, Pub/Sub | Emulators where available | Real services |
| SQS, SNS, DynamoDB | Local AWS emulation | Real AWS |

### Concurrency and failure analysis

The test suites themselves have failure modes:

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Flaky conformance test (real broker timing) | Repeated runs disagree | Test moved to a quarantine list with an owner and fixed within a sprint | Simulation failures are never flaky; they replay |
| Emulator diverges from the real service | Nightly real-service run fails | Case marked emulator-incompatible; real run is authoritative | Certification uses real services |
| Simulator model diverges from a real database | Conformance passes in simulation, fails for real | Model corrected; case added to both | Conformance kit is the ground truth for store semantics |
| Benchmark noise | Variance above threshold | Pinned hardware; repeated runs; report confidence intervals | No claim without reproducible data |

### Performance considerations

- Per-PR budget: under 30 minutes wall-clock with parallel adapter jobs; only changed adapters run the full kit per PR.
- Simulation runs 1,000 seeds per PR across all cores; each seed is independent.
- Containers are reused across test classes within an adapter job; each test uses its own tenant or schema for isolation.

### Configuration

| Setting | Default | Notes |
|---|---|---|
| `SIM_SEEDS` | 1,000 (PR), 1,000,000 (nightly) | Simulation seeds |
| `SIM_SEED` | none | Replay one seed |
| `CONFORMANCE_REAL_CLOUD` | `false` (PR), `true` (nightly) | |
| `BENCH_PROFILE` | `smoke` (PR), `full` (nightly) | |

### Observability

Test runs export results (pass, fail, not applicable per case, adapter and target) to the certification report, and the scale suite exports the same OpenTelemetry metrics as production, so dashboards used in operations are validated by the tests.

### Testing

This page is the testing plan. Its own quality checks: mutation testing on the offset tracker, scheduler and limiter (surviving mutants reviewed each release), and a coverage report that flags any invariant in this page without a simulation or property test.

### Open questions

- Whether to model the lease-and-fence and watermark protocols in TLA+ before stage 5.
- How many simulation seeds per PR keep the budget while catching regressions (to tune from stage 3 data).
- Whether certification reports should be published per adapter version on the documentation site.
