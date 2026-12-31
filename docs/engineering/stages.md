# Stage status

What is built, what is not, and where the code differs from the design. Updated with every change that moves something between the lists. The roadmap is in the [roadmap](roadmap.md).

Next work and priorities: [version 1.0 plan](v1-plan.md), [roadmap](roadmap.md). Competitor comparison: [feature parity](feature-parity.md).

## Delivery order

Decided by the product owner on 2026-12-06. Each step is finished and verified before the next starts.

| Order | Scope | Verified by |
|---|---|---|
| 1. Core | Local dispatch, policy and manifest, messaging core (envelope, in-memory transport, outbox and inbox, PostgreSQL store, lightweight sagas, scheduling), testing kit | Unit, property and Docker-based integration tests; allocation gates |
| 2. Azure stack | Azure Service Bus transport, Azure SQL (SQL Server) store, Cosmos DB store, Azure Functions and Container Apps hosting, Azure Monitor and OpenTelemetry export, Key Vault and Entra ID caller identity, Durable Task for long workflows | Local emulators and containers (Service Bus emulator, SQL Server, Cosmos DB emulator, Azurite) in CI; a real Azure subscription in the nightly workflow, which needs an account that does not exist yet |
| 3. Other clouds (planned) | Amazon SQS/SNS, DynamoDB, Lambda and ECS hosting, CloudWatch; Google Pub/Sub, Firestore and Spanner, Cloud Run, Cloud Monitoring; Kafka stays cloud-neutral and may come earlier; RabbitMQ is built (see below) | LocalStack and the Pub/Sub emulator in CI; real accounts nightly |

Built from rows 2 and 3 (details in the sections below): the Azure Storage Queues transport, the Azure Service Bus transport, the Azure Functions trigger adapter, the SQL Server store through the EF Core store, the Key Vault key provider, Entra app-only callers, the Event Hubs transport, the Cosmos DB store, the claim check on Blob Storage and the Container Apps and Azure Monitor packages. Not built: Durable Task, and everything else in row 3. None of the built Azure parts has run against a real Azure service. Transports and stores are separate packages, so row 1 never depends on a cloud SDK, and the conformance kit is the gate every adapter must pass before it ships.

## Stage 1: local core

### Built and tested

| Area | What exists |
|---|---|
| Contracts (`Sinew.Abstractions`) | `ICommand`, `ICommand<T>`, `IQuery<T>`, `IEvent`, handlers, `IDispatcher`, `DispatchResult<T>`, `DispatchProblem`, `DispatchFailedException`, caller types, `[Access]`, `[PublishStrategy]`, `[HandlerLifetime]` |
| Dispatcher and pipeline (`Sinew`) | Admission, access guard, validation, resource authorizer, struct-based behaviors, before/after/finally hooks, events (sequential and parallel), telemetry |
| Source generator | Handler discovery, batch handlers included, one generated route per message, module registration with the lifetime chosen by `[HandlerLifetime]`, generic handlers closed over the closed generic messages written in the project, `[Use]` and `[assembly: ApplyBehavior]`, diagnostics `SNW0001` to `SNW0009`, `SNW0011`, `SNW0012`, `SNW0016` to `SNW0018` |
| `Sinew.Testing` | `TestHost`, which also runs hosted services after `StartHostedServicesAsync`, `FakeDispatcher`, `TestCaller`, `MessageLog`. With `UseSharedInMemoryTransport` and `WaitForSettlementAsync` of the in-memory transport, one test runs several services on one broker (2026-12-23, `TestHostMessagingTests` and `SettlementWaitTests`, `net10.0` and `net11.0`) |
| Samples | `samples/GettingStarted` and `samples/GenericHandlers`, published with Native AOT |
| Benchmarks | `benchmarks/Sinew.Benchmarks`, with MediatR 12.5.0 listed for comparison |
| Repository | CI, CodeQL, dependency review, release workflow, docs site build |

### Not built in stage 1

Items that this list named when stage 1 was written and that exist now are listed first, so a reader who has the old list can see what moved. The code decides.

Built since this list was written:

- `StreamAsync` and stream behaviors (`IStreamQuery<T>`, `IStreamBehavior<,>`; guide: `guide/handlers/streaming.md`).
- The analyzers `SNW0201` (blocking on async) and `SNW0601` (personal data in a message that is not encrypted), with the code fixes convert to await, generate a handler stub and add `[Encrypted]`, in `Sinew.Analyzers` and `Sinew.Analyzers.CodeFixes`.
- MediatR compatibility shims, in the package `Sinew.Compat.MediatR` (tests: `tests/Sinew.Compat.MediatR.Tests`; sample: `samples/Migration.FromMediatR`).
- The validation adapter over `Microsoft.Extensions.Validation` (DataAnnotations), in the package `Sinew.Validation`. Sinew's own `IValidator<T>` remains the primary path.
- An entry adapter that creates user callers, in `Sinew.AspNetCore` (`HttpCaller`, `MapCommand`, `MapQuery`, idempotent POST, Entra app-only callers).
- Compile-checking the C# samples of the documentation pages in CI (`docs/scripts/check-samples.mjs`, run by `.github/workflows/docs.yml`), for the pages it lists.
- Message-body encryption, partitioned (ordered) consumption and batch processing, the outbox, inbox, idempotency, sagas, scheduling, transports and stores: see the sections below.

Still not built:

- Analyzers `SNW0101` and `SNW0102`. Only the generator diagnostics `SNW0001` to `SNW0009`, `SNW0011`, `SNW0012` and `SNW0016` to `SNW0018`, and the analyzers `SNW0201` and `SNW0601`, exist.
- A generated `AddSinew()` that registers the modules of every referenced project. Each module is registered by calling its own `Add{Name}Module()`.
- Comparison benchmarks against Mediator and DispatchR, and the interceptor spike (S1). Not re-checked for this edit.
- Tenant catalog, per-tenant stores, row-level security and fair scheduling. The tenant is carried on the caller and the envelope and is part of every stored key (`docs/guide/multi-tenancy.md`).

### Where code and design differ

The decisions taken while building are listed in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md) under "Implementation, stage 1". The ones readers are most likely to trip over:

- You call `AddSinew()` and one `Add{Name}Module()` per project; there is no single generated registration yet.
- The package set (`Sinew.AspNetCore`, `Sinew.Messaging`, stores, transports) now exists. Packages not built are listed under each section's "Not built" list.
- Outbox order is commit order (roadmap 0.6, [ADR M2](../adr/M2-outbox-ordering.md)). The PostgreSQL store draws the outbox `sequence` at commit under a lock, so staging transactions commit one at a time; the design pages that show an identity column describe the earlier layout. The in-memory store always did this. Verified on PostgreSQL 17.6 in Docker, not on a standby, not at production scale.

### Known limitations

Found by independent reviews of this stage and not fixed. Each is a gap a user can hit; none is hidden by a test. The items that were fixed after the second review are listed in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md).

- **Events from other assemblies.** A handler for a base type or interface declared in another assembly is attached to the public, non-generic, concrete events declared in assemblies that reference `Sinew.Abstractions`. Events in assemblies that do not reference it cannot be events, so none are missed. The generator walks those assemblies on every compilation, which costs time in a solution with very large contract assemblies; this has not been measured. Internal events of another assembly are not reachable, by design.
- **Concurrent dispatches in one scope share one nesting counter.** Kept on purpose: tracking depth per async flow needs an `AsyncLocal`, which costs an allocation per dispatch and would give back the gain in [Performance](#performance). Many `SendAsync` calls started at once in a single scope count towards `MaxNestingDepth` together, so a limit lower than the fan-out rejects some of them with `max-nesting-depth`. Parallel event handlers are not affected: they carry the depth into their child scope.
- **Result types after hooks.** Result types are compared by symbol, ignoring nullable annotations and tuple element names, but an after hook (`IAfterHandler<,>`) must still be declared on the same result type as its handler.
- **Generator edge cases.** A behavior's `notnull` and `allows ref struct` constraints are not checked (types, `class`, `struct`, `unmanaged` and `new()` are), and a nullable annotation that breaks a constraint gives a compiler warning in the generated code; a derived record of a handled message reports `SNW0001`; the module name defaults to the last assembly segment, so `A.Core` and `B.Core` collide unless one sets `<SinewModuleName>` (the property reaches the generator through the package's `buildTransitive` props; checked in a generator test, in the package contents, and in a throwaway project that referenced the packed package).
- **Incremental cache.** Source locations are part of the extracted facts, so adding a line above a handler in the same file re-runs planning and emission for the assembly. The emitted text does not change, so later compilation steps still use the cache.
- **Parallel publish and exceptions.** Parallel publish throws an `AggregateException` of every failure where sequential throws the original exception. This is the designed behaviour, so catch both when the strategy can change.
- **Telemetry.** `docs/reference/metrics.md` lists many instruments and tags that are designed but not emitted; the page says which ones stage 1 emits.
- **Stored but unused.** `CallerContext.Entry` and `CallerContext.Reason` are kept for the audit records of a later stage. Nothing reads them yet.
- **Test host.** `FakeDispatcher` returns `default` for a message nobody configured, unless the test calls `Strict()`, which throws for a command or query that returns a result and has none set up. Strict is opt-in because making it the default would break tests that only inspect `Sent`.

### Performance

Measured with `benchmarks/Sinew.Benchmarks` (BenchmarkDotNet default job, `--memory`) on .NET 10.0.15, Intel Core i7-10700K, one DI scope, a query that returns its argument. The benchmark creates the message once, outside the timed call, so it measures dispatch and not message allocation. Results from one machine are indicative, not a guarantee.

| Case | Mean | Allocated per call |
|---|---|---|
| Direct call to a DI-resolved handler (baseline) | 35.2 ns | none |
| Sinew, no behaviors | 73.1 ns | none |
| Sinew, two behaviors | 143.1 ns | none |
| MediatR 12.5.0, two behaviors | 154.8 ns | 584 B |

The baseline moves between about 27 and 35 ns from run to run on this machine, so the difference is the figure to read, not the absolute numbers. Across runs, Sinew with no behaviors added about 38 to 52 ns over the direct call.

**Against the design target.** The target is at most 50 ns added over a direct call, with no behaviors, on a warmed internal route. It is met for that case on this machine, with little margin: the top of the observed range is 52 ns. It is not met with behaviors. Two behaviors add about 110 ns, roughly 35 ns each; most of that is the scoped DI lookup that creates each behavior instance. The separate target of at most 120 ns for three behaviors has not been measured. Sinew and MediatR with two behaviors are within about 10 ns of each other here, so no claim of being faster is made.

What changed, in order of effect: the route entry no longer starts an async state machine when the dispatch completes synchronously; `Failure` became a class so `Outcome<T>` is small and a success carries no failure struct; the access gate reads the caller once and returns an enum, building a failure only on rejection; and route lookup calls `FrozenDictionary.TryGetValue` directly instead of through the read-only dictionary interface. A no-behavior dispatch went from about 189 ns to about 73 ns (those earlier runs created the message inside the timed call, so the two sets are not strictly comparable).

Not done: a per-scope cache of handler and behavior instances would lower the behavior cost, but it would mostly help a benchmark that dispatches many times in one scope, and it changes what a transient registration means. It was left out.

### Verification status

| Check | Status |
|---|---|
| Tests, whole solution | About 5,700 tests pass on `net10.0` and `net11.0`, on Linux and Windows in CI. The SQL Server and Docker-based tests run only where the database or Docker is available; the rest are skipped with a message that says why |
| Native AOT publish and run | `net10.0` and `net11.0` for the seven packages in the verified set, with no warnings; see [Production hardening](#production-hardening) |
| Long route file names | On 2026-12-23 (Windows, SDKs 10.0.116 and 11.0.101) a project with `EmitCompilerGeneratedFiles` and closed generic messages of over 255 characters built and ran, with the same file names on both SDKs. Before the file name was limited to 120 characters it failed with `CS0016`, seen on SDK 11.0.101 |
| Coverage | Collected in CI (`--coverage`, Cobertura files in the test results artifact). The 90% line and 85% branch targets are in [engineering standards](engineering-standards.md); no CI step enforces them. Figures per assembly are in the [test plan](test-plan-dispatch.md) |
| Package validation (`dotnet pack`) | Runs on every pack, against the baseline set in `build/Packaging.props` (see [release mechanics](release-mechanics.md)) |
| Release workflow | Published `1.0.0-rc.1` and `1.0.0-rc.1.3` with all 17 packages, `1.0.0-rc.2`, `1.0.0-rc.3` and `1.0.0` with all 18, and `1.1.0-rc.1` and `1.1.0-rc.2` with all 23. It needs a `nuget` environment with a required reviewer and a nuget.org trusted-publishing policy for `release.yml` (no API key secret) |

## Dispatcher to outbox (roadmap 0.1)

`PublishAsync` of an integration event stages it in the outbox. Decisions and options: [ADR M1](../adr/M1-dispatcher-to-outbox.md). Guide: [publishing integration events](../guide/messaging/publishing-integration-events.md).

### Built and tested

| Area | What exists |
|---|---|
| Contracts (`Sinew.Abstractions`) | `IIntegrationEvent`, `[Message(name, Version = n)]` |
| Dispatcher (`Sinew`) | `PublishAsync` of an `IIntegrationEvent` never runs local handlers; it hands the event to an internal publisher seam, denies a scope with no caller, honours a cancelled token, and throws `InvalidOperationException` when messaging is not configured |
| Registration (`Sinew.Messaging`) | `AddSinewMessaging(m => ...)`, `SinewMessagingBuilder` (`UseInMemoryStore`, `AddContract<T>`, `Shards`, `ServiceName`, `ConfigureRelay`), `StoreTransactionAccessor` (`Current`, `Use`) |
| Store and transport registration | `UsePostgreSql(NpgsqlDataSource)` and `UsePostgreSql(Func<IServiceProvider, NpgsqlDataSource>)`; `UseInMemoryTransport()`, and `UseSharedInMemoryTransport(transport)` for several service providers on one broker |
| Sample | `samples/OutboxShop`: PlaceOrder writes the order and publishes OrderPlaced in one PostgreSQL transaction; the relay sends; an inventory consumer reserves stock once. Run by `OutboxShopSampleTests` |
| Metric | `sinew.outbox.publish`, tag `sinew.staging` (`transaction`, `own-transaction`) |

### Not built (rest of 0.1 and neighbours)

- Contract registration emitted by the source generator, and `[OrderingKey]` on a property. Contracts are registered with `AddContract<T>`, one call each.
- `PublishAsync` itself does not call `IEventHandler<T>` for an integration event; the consumer host (0.2, below) does, after the message went through the outbox and a subscription.
- `[Transactional]` unit of work: the application calls `StoreTransactionAccessor.Use` itself. The EF Core store (3.3) joins through `Join(db)`; see [EF Core store](#ef-core-store-roadmap-3-3).
- Analyzer SNW0202 (publish outside a transaction). The `own-transaction` counter is the only signal.
- Inheriting the transaction in child scopes (parallel event handlers), correlation and causation on `PublishAsync`, `PublishToTopicAsync`, `PublishOptions`, best-effort delivery, remote commands through `SendAsync`, routing by pattern.
- Any transport other than in-process. No real broker was exercised.
- The ordering defect found at this stage was fixed later (0.6): the sequence is assigned at commit.
- `samples/OutboxShop` is not published with Native AOT and no AOT run was made of the messaging packages. Superseded for the messaging packages: see [Production hardening](#production-hardening).

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with PostgreSQL 17.6)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings, 0 errors |
| New tests, per target framework | 38: 6 dispatcher, 24 messaging (11 publish, 8 registration, 5 crash), 8 PostgreSQL (5 outbox, 3 sample) |
| Tests on `net10.0` and `net11.0` | Pass, whole solution, including the allocation gates in `tests/Sinew.Tests` and the PostgreSQL integration tests |
| Crash between commit and send | Tested on the in-memory store and PostgreSQL: nothing is lost |
| Crash after send, before mark | Tested on both: the resend carries the same message ID and the inbox runs the handler once |
| Rollback of the business transaction | Tested on both: nothing is staged. Checked by breaking the publisher: the rollback tests fail |
| Sample | Ran against a PostgreSQL 17.6 container: 1 order, 1 reservation |
| Not verified | Native AOT of the messaging packages and the sample; any broker; behaviour under concurrent publishers (ordering, 0.6). Native AOT and trimming of the messaging packages: see [Production hardening](#production-hardening) |

## Consumer host and messaging observability (roadmap 0.2 and 0.7)

Decisions: [ADR M3](../adr/M3-consumer-host.md). Guide: [consumer host](../guide/messaging/consumer-host.md).

### Built and tested

| Area | What exists |
|---|---|
| Configuration | `SinewMessagingBuilder.Subscribe(destination, consumer, configure?)`, `UseHost(configure?)`, `SubscriptionOptions`, `MessagingHostOptions` |
| Hosted services (internal) | Maintenance (saga tombstone purge), relay (graceful stop with a final cycle, abort after `ShutdownTimeout`, leases released on stop), receivers (drain, then cancel; unfinished messages return to the broker) |
| Sagas (added 2026-12-23) | `SubscribeSagas(destination, consumer, sagas, configure)`: one or more sagas in one supervised subscription, definitions from services, a timeout destination checked at start, quarantine replay. Tested in memory on .NET 10 and .NET 11 (`SagaSubscriptionTests`); not run on another store or transport |
| Event handlers | A subscription calls `IEventHandler<T>` of an integration event through the generated route, in a scope with a `Workload` caller and the consumer's store transaction |
| Takeover | A second host takes over leases after a graceful stop at once and after a kill when the lease lapses; claimed rows are sent again with the same message ID and the inbox handles once |
| Spans | `create`, `send` (links to each `create`), `process {contract}`; W3C `traceparent` and `tracestate` in envelope headers |
| Metrics | `sinew.relay.resent`, `sinew.relay.batch.size`, `sinew.relay.send.duration`, `sinew.relay.latency`, `sinew.consumer.duration` |
| Health checks | `OutboxRelayHealthCheck`, `MessageStoreHealthCheck` |
| Sample | `samples/OutboxShop` runs the relay and the consumer through the host, with health checks; `OutboxShopSampleTests` covers it (4 tests, PostgreSQL) |
| Core change | `Sinew`: internal `ILocalEventDelivery`, `Dispatcher.PublishAsync` split into a generic local publish and a boxed entry, internal `ActivitySource` accessor. No public API change in `Sinew`; envelope format and store SPI unchanged |

### Not built

- Partitioned or batch processing in the host. Superseded: see [batch processing and ordered consumption](#batch-processing-and-ordered-consumption-roadmap-2-1-and-2-2).
- Retention of inbox and outbox rows: the store SPI has no operation for it.
- Gauges for outbox backlog and oldest age, so the relay check cannot see a backlog.
- Settle and saga spans, the `messaging.system` tag, and `sinew.relay.circuit.state`.
- Restart of a receiver that fails after start; access denial and quarantine (0.3).
- Any transport other than in-process. No broker, and no Native AOT run of the messaging packages. Superseded for the messaging packages: see [Production hardening](#production-hardening).

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with PostgreSQL 17.6)

| Check | Status |
|---|---|
| New tests, per target framework | 40 in `tests/Sinew.Messaging.Tests/Hosting` (11 host, 6 shutdown and takeover, 3 maintenance, 10 health checks, 6 tracing, 4 metrics), plus 4 sample tests on PostgreSQL |
| Kill and restart | Tested in memory: a host stops with claimed rows and a held lease, another takes over, nothing is lost, the inbox handles once. Not tested against PostgreSQL or a real process kill |
| Timing | Tests use a fake clock moved by a real timer while waiting for events, with a 30-second guard that only turns a hang into a failure. The sample tests use real time |
| Not verified | Behaviour with a broker; Native AOT; load; a relay idle poll longer than the lease lifetime. Native AOT and trimming of the messaging packages: see [Production hardening](#production-hardening) |

## Azure Storage Queues transport (M7)

`Sinew.Transport.AzureStorageQueues` sends and receives through Azure Storage Queues. Decisions, limits and what is not verified: [ADR M7](../adr/M7-azure-storage-queues.md). Guide: [Azure Storage Queues](../guide/transports/azure-storage-queues.md).

### Built and tested

| Area | What exists |
|---|---|
| Package | `Sinew.Transport.AzureStorageQueues`: `AzureStorageQueuesTransport`, `AzureStorageQueuesOptions`, `UseAzureStorageQueues` (connection string, or a client factory) |
| Send | One put per message in order; binary frame of at most 49152 bytes (64 KiB after Base64); native delay up to 7 days; no queue expiry; oversize and over-cap delay fail with the prefix rule (`SendBatchException`) |
| Receive | Polling with backoff, `MaxInFlight` slots, visibility timeout, lease renewal, dequeue count as delivery count, complete = delete, retry = visibility, reject = delete, graceful stop |
| Capabilities | Declared through the existing `TransportCapabilities`: no ordering, no native deduplication, no dead-letter queue, native delay to 7 days, lease renewal, 48 KiB |
| Startup refusal | Ordered route or subscription, topics, consumer modes other than competing, invalid queue names, inconsistent options |
| Sample | `samples/StorageQueuesShop` (in-memory outbox, Azurite or a storage account), run by `OutboxRelayEndToEndTests` |
| Metric | `sinew.consumer.lease.lost`, tags `messaging.system`, `messaging.destination.name` |

### Not built

- An outbox row whose message exceeds 48 KiB blocks its shard unless a claim-check store is registered ([ADR M19](../adr/M19-claim-check.md)).
- A poison queue. A rejected message is deleted; the database quarantine (0.3) is the planned record.
- Marking routes ordered from contracts that declare an ordering key (consumer host). Until then a keyed contract on this transport has no order and nothing refuses it.
- Any run against a real storage account, Entra ID authentication, throughput and cost figures, Native AOT publish. Superseded for the messaging packages: see [Production hardening](#production-hardening).

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with Azurite 3.38.0)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings, 0 errors |
| Tests of this package, per target framework | 81 per target framework: 40 unit (no Docker), 8 conformance, 27 specific, 6 end-to-end. Passed twice in a row on `net10.0` and `net11.0`. The whole solution passed except one test of this package that raced its own competing receiver on its first run; fixed by starting the competitor after the first delivery |
| Conformance kit CK-T01 to CK-T05 | Passes against Azurite (8 cases) |
| Not verified | Real Azure behaviour; throughput; cost; Entra ID; Native AOT. Native AOT and trimming of the messaging packages: see [Production hardening](#production-hardening) |

## Azure Service Bus transport and Azure Functions adapter (roadmap 1.8, M12)

Decisions and options: [ADR M12](../adr/M12-azure-service-bus-and-functions.md) (Accepted). Guides: [Azure Service Bus](../guide/transports/azure-service-bus.md), [Azure Functions trigger](../guide/transports/azure-functions.md). Built and merged.

### Built and tested

| Area | What exists |
|---|---|
| Package | `Sinew.Transport.AzureServiceBus`: `AzureServiceBusTransport`, `AzureServiceBusOptions`, `ServiceBusTopologyMode`, `ServiceBusTopologyException`, `UseAzureServiceBus` (namespace and `TokenCredential`, default `DefaultAzureCredential`), `UseAzureServiceBusEmulator` (connection string, must contain `UseDevelopmentEmulator=true`) |
| Entities | Queues, topics, one subscription per consumer; mapping by option; subscription name defaults to the consumer name |
| Topology (SG-06) | `Existing` (default, creates nothing, startup check names the missing entity), `CreateMissing` (explicit), `ExistingUnchecked` (no management call) |
| Send | SDK message batches split in order, prefix rule on failure, native duplicate detection through `MessageId`, scheduled delivery, session ID from the ordering key for session destinations |
| Receive | Slot-based `MaxInFlight`, lock renewal, lost-lock detection (`sinew.consumer.lease.lost`), dead-letter with reason, description and properties, delayed retry by scheduled copy (queues) or held lock (subscriptions, sessions), sessions served one message at a time, graceful stop |
| Capabilities | Native deduplication (when configured), delay, dead-letter, lease renewal; message-group ordering only with a session destination; no broker-side filtering |
| Package | `Sinew.Transport.AzureFunctions` (SG-07): `ServiceBusTriggerAdapter`, `AddSinewServiceBusTrigger` |
| Core | `SubscriptionSinks` in `Sinew.Messaging`: the sink of a subscription without starting receivers |
| Tests | Per target framework: 103 for the transport (conformance kit CK-T01 to CK-T05 plus sender, receiver, session, topology and configuration tests), 19 for the adapter, 3 in `Sinew.Messaging.Tests`, 5 in `DocSamples.Tests` |

### Not built

- Topic filters and rules; per-instance broadcast; tier detection for the message size.
- Ordering from contracts: the consumer host never marks routes ordered, so sessions come from the destination mapping.
- Batch and session-enabled Functions triggers; honouring a retry delay in a trigger.

### Verification status (2026-12-07, Windows, SDKs 10.0.x and 11.0.100)

| Check | Status |
|---|---|
| Conformance kit | Passes against a **fake client seam** (subclasses of the SDK types over an in-process broker written from the documentation) |
| Service Bus emulator | **Run on 2026-12-07** (emulator 2.0.1, SQL Server 2022, in containers; opt-in with `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y`, nightly `emulator.yml`, not in the default build): conformance kit CK-T01 to T06, the management endpoint and existing-topology checks, duplicate detection, dead-letter, maximum delivery count, scheduling, delayed retry, lock renewal, sessions, size limit, and the Interop filter-routing scenario against real subscription rules. One transport defect fixed and the fake aligned; differences are in the [guide](../guide/transports/azure-service-bus.md#the-emulator). The `UseAzureServiceBusEmulator` registration was not exercised |
| Real namespace, Entra ID, Functions host | **Not run** |
| Native AOT | Not claimed on either package (`IsAotCompatible=false`) |

## RabbitMQ transport (M17)

`Sinew.Transport.RabbitMq` sends and receives through RabbitMQ over AMQP 0-9-1. Decisions and options: [ADR M17](../adr/M17-rabbitmq-transport.md). Guide: [RabbitMQ](../guide/transports/rabbitmq.md). Added for 1.0 on 2026-12-10 at the owner's decision, after the release candidates: it is not in `1.0.0-rc.1.3`.

### Built and tested

| Area | What exists |
|---|---|
| Package | `Sinew.Transport.RabbitMq`: `RabbitMqTransport`, `RabbitMqOptions`, `RabbitMqTopologyMode`, `RabbitMqQueueType`, `UseRabbitMq` (AMQP URI, or a `ConnectionFactory`). `RabbitMQ.Client` 7.3.0. Not claimed for Native AOT |
| Destinations | A durable queue, or a fan-out exchange with one queue per consumer (`exchange.consumer`, or a mapped name). Quorum queues by default, classic optional, `x-delivery-limit=-1` so the broker never drops a message on its own |
| Send | Persistent messages, publisher confirms, one serialized channel per sender; `mandatory` for a queue send, and for an exchange named in `RequireBoundQueue` (added 2026-12-30, off by default); failures follow the prefix rule (`SendBatchException`); size limit from `MaxMessageBytes` |
| Receive | Prefetch equals `MaxInFlight`; deferred messages stay unacknowledged; graceful stop returns unfinished messages; backlog reported to `sinew.consumer.backlog` |
| Retry | TTL queues `<queue>.retry.<ms>` (1 s, 5 s, 30 s, 2 min, 10 min, 1 h), delay rounded up; the delivery count survives in `sinew.redeliveries` |
| Reject | A copy in `<queue>.dead` with the reason as headers; or dropped when `DeadLetterQueue` is off |
| Ordering | `x-single-active-consumer` with one message in flight; retries held in the consumer; a route and subscription that disagree are refused with an explanation |
| Topology | `CreateMissing` (default), `Existing` (checks, names the missing entity), `ExistingUnchecked` |
| Faults | The receiver reports a fault for a deleted queue and for a channel the broker closed with 311, 312, 313, 403, 404, 405 or 406; a cut connection is recovered by the client |
| Startup refusal | Topic templates and patterns, consumer modes other than competing, names starting `amq.`, a connection factory without automatic and topology recovery, inconsistent options |
| Routing key and MQTT (added 2026-12-24) | `IncomingEnvelope.NativeRoutingKey`, kept across retries, ordered retries, the dead-letter copy and quarantine. `RabbitMqMqttBridgeTests` publishes with an MQTT 5 client to the MQTT plugin and reads through a wire profile ([ADR M17, addendum](../adr/M17-rabbitmq-transport.md#addendum-2026-12-24-the-routing-key-and-mqtt), [guide](../guide/transports/mqtt.md)). Not tested: Event Grid, topic permissions |
| Metric | `sinew.consumer.lease.lost` and `sinew.consumer.backlog`, tag `messaging.system` = `rabbitmq` |

### Not built

- Stream queues, broker-side filtering, routing keys, topic exchanges, native delayed delivery (the delayed-message plugin).
- Sharing one broker with a MassTransit or other framework's exchanges: the transport reads and writes queues you name.
- Native AOT and trimming.

### Verification status (2026-12-10, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with RabbitMQ 4.1.8)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings, 0 errors |
| Tests of this package, per target framework | 63 per target framework: 30 without Docker, 11 conformance, 22 specific (behaviour, a connection cut through a TCP proxy, the outbox relay to a `MessageConsumer`). All passed on `net10.0` and `net11.0` |
| Conformance kit | Passes against the container |
| Broker behaviour checked by a test | The delivery limit (removing `x-delivery-limit` makes the test fail), retry queues, single active consumer, publisher confirms, the channel close codes |
| Not verified | A cluster or a failover, a managed broker, TLS, the consumer acknowledgement timeout, throughput and latency, Native AOT |

## Scheduling and idempotency (roadmap 0.4 and 0.5)

Decisions and options: [ADR M5](../adr/M5-scheduling-and-idempotency.md). Guides: [scheduling](../guide/messaging/scheduling.md), [idempotency receipts](../guide/durability/idempotency-receipts.md).

### Built and tested

| Area | What exists |
|---|---|
| Scheduling (`Sinew.Messaging`) | `IMessageScheduler` (`ScheduleAsync` at a time or after a delay, `CancelScheduledAsync`), `ScheduledMessageId` (text), staged through the outbox transaction path; clock is `TimeProvider` |
| Recurring | `RecurringSchedule.Every` and `.Cron` (5 or 6 fields, UTC, in-house parser), `builder.Recurring(name, schedule, message, missed)`, `ConfigureRecurring`, `RecurringScheduler` (`SyncAsync`, `TickAsync`, `RunAsync`, `OccurrenceId`), `Missed.RunOnce` and `Missed.Skip` |
| Idempotency (`Sinew.Messaging`) | `IdempotentExecutor` (low-level bytes form and typed JSON form, `PurgeExpiredAsync`), `IdempotencyOptions`, `ConfigureIdempotency`, `IdempotencyStatus` |
| HTTP (`Sinew.AspNetCore`) | `.WithIdempotency(requireKey, window)` on `MapCommand`: `Idempotency-Key`, stored 200 and 204 responses, `Idempotent-Replayed`, 409 on a different request or an in-flight timeout, 400 on a missing or malformed key |
| Store SPI | Optional `IReceiptTransaction` and `IRecurringTransaction` on the store transaction; implemented by the in-memory and PostgreSQL stores. PostgreSQL gained the `receipt` and `recurring` tables (schema version unchanged). The EF Core store implements both on SQL Server and PostgreSQL since 2026-12-23, with the same two tables and its schema version unchanged; on a database whose script has not run again, retention skips receipts. Tests: `ReceiptsAndSchedulesTests` and both kits |
| Conformance kit | Three cases added to `StoreConformanceTests` (cancel under an open transaction), and opt-in `ReceiptStoreConformanceTests` (10 cases) and `RecurringStoreConformanceTests` (8). Both stores pass |
| Samples | `samples/OutboxShop`: `PlaceOrderOnce` (receipt, order, event and reminder in one transaction), reminders, a recurring report; `samples/DocSamples/HttpIdempotency.cs` (compiled only) |
| Hosted loop (added 2026-12-23) | `MessagingHostOptions.RunRecurring`, off by default; a schedule that cannot be staged fails the host start; ends before the relay on stop. Expired receipts are deleted by the retention loop. Tests: `RecurringHostTests` |
| Metrics | `sinew.schedule.scheduled`, `sinew.schedule.cancelled`, `sinew.recurring.runs`, `sinew.idempotency.requests` |

### Not built

- Recurring overlap policy, pause, resume, trigger, time zones, orphan marking, the operator CLI.
- A cancellation tombstone and native broker scheduling. Cancel after the relay claimed the row returns `false` and the message is sent.
- The `[Expires]` attribute and `PublishOptions.DeliverAt`. Expiry is built as `StageOptions.ExpiresIn`.
- `[Idempotent]`, the `[Transactional]` unit of work, `Sinew:Idempotency:*` configuration, time-partitioned receipt drop.
- On an HTTP route the executor owns the transaction, so a handler's writes to its own database are not atomic with the receipt (the sample shows the joined form that is).
- The EF Core store does not implement the two capability interfaces yet.
- Message IDs are strings now (see [string identity and wire profiles](#string-identity-and-wire-profiles-roadmap-1-6)); schedule IDs no longer convert.

### Where code differs from the design

The design pages describe `dispatcher.ScheduleAsync`, a lease per recurring schedule, `[Idempotent]` on the message, and a receipt returned only after the access check. The code uses `IMessageScheduler`, a version compare-and-set and `.WithIdempotency()` on the route. At first it checked access inside the dispatch only; since `1.0.0-rc.2` a replay runs the access steps of the route first, as designed ([threat model](threat-model.md) F18). The pages carry a note where they differ. The full list is in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md).

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with PostgreSQL 17.6)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings, 0 errors |
| Tests on `net10.0` and `net11.0` | Whole solution passes on both. Messaging.Tests 267, AspNetCore.Tests 111, PostgreSql.Tests 86 passed and 3 explicit tests skipped, per target framework |
| New tests, per target framework (approximate) | Scheduler 18, recurring schedule 9 methods (cron table and a property test against a brute-force oracle), recurring scheduler 15, executor 19, kit cases on each store 21, PostgreSQL scheduling 5 and receipts and recurring 7, HTTP idempotency 17, sample 3 |
| Crash and retry | Tested: failed work, a commit failure after the work, a failed tick, a restart between request and retry |
| Concurrent duplicates | Tested: 8 callers for 50 keys in memory, 6 callers across two processes for 20 keys on PostgreSQL, 12 concurrent HTTP requests, two schedulers over 100 and 10 due times |
| Cancel races | Tested: 200 rounds of cancel against the relay in memory, 60 on PostgreSQL |
| Schedules across a restart | Tested on a fake clock with a second provider over the same PostgreSQL schema |
| Docs | `npm --prefix docs run build` and `check-samples` pass |
| Not verified | Native AOT and trimming (`Sinew.AspNetCore` now references `Sinew.Messaging`; `samples/ShopApi` was not republished); any broker; the cost of a keyed request (no benchmark); the EF Core store; clock skew between instances. Native AOT and trimming of the messaging packages: see [Production hardening](#production-hardening) |

### Repository caveat

The repository uses the SHA-256 object format (64-character commit IDs). Pushes to `github.com` work, and `actions/checkout` reads it: CI, CodeQL and Docs ran on `develop` and CI (Linux and Windows build and test, Native AOT publish, pack) passed. The first CI run found a test that only fails in CI: snapshot files were located through `[CallerFilePath]`, which deterministic CI builds rewrite; fixed. The release workflow has never run. SourceLink stays switched off because its GitHub task accepts only 40-character IDs. If that matters, recreate the repository with the default SHA-1 format and move the commits across.

## EF Core store (roadmap 3.3)

Package `Sinew.Store.EntityFrameworkCore`, for SQL Server and PostgreSQL. Decisions and limits: [ADR M4](../adr/M4-efcore-store.md). Guide: [EF Core message store](/guide/stores/entity-framework-core).
## Message-body encryption (roadmap 2.3)

Contracts whose type is marked `[Encrypted]`, or that are registered with `encrypt: true`, have their payload encrypted with AES-256-GCM. Decisions, threat model and options: [ADR M6](../adr/M6-message-encryption.md). Guide: [message-body encryption](../guide/security/encryption.md). Sinew supplies the control; it does not certify compliance and it does not hold keys.

### Built and tested

| Area | What exists |
|---|---|
| Model | `modelBuilder.AddSinewMessaging(schema)` maps outbox, inbox, saga and lease, excluded from EF Core migrations. `UseSinewMessaging()` on the options builder |
| Store | `EfCoreMessageStore<TContext>` (`IMessageStore`, `ILeaseStore`); `Join(context)` returns `EfCoreStoreTransaction<TContext>`, which stages through the change tracker so the next `SaveChanges` writes the outbox row with the business rows; `UseEntityFrameworkCore<TContext>()` registers it |
| Schema | `EfCoreSchema.Script`, `EnsureAsync`, `CurrentVersion` (1): idempotent script (an embedded `.sql` resource, see [SQL assets](#sql-assets-adr-m15)), schema lock, version check. Message IDs and keys are text; SQL Server key columns use a BIN2 collation |
| Commit order | PostgreSQL: deferred trigger and advisory lock, numbering all of a transaction's rows in staging order. SQL Server: `sp_getapplock` plus `sp_sequence_get_range` in a step run just before COMMIT by a `DbTransactionInterceptor`; claims take the lock in shared mode |
| Sample | `samples/EfCoreShop`: place an order and publish in one `SaveChanges`; relay; inventory consumer reserves once. Run by `EfCoreShopSampleTests` on both providers |
| Tests | 142 per target framework in `Sinew.Store.EntityFrameworkCore.Tests`: the whole conformance kit (CK-S01 to CK-S19) in owned and joined form on both providers, joined-transaction cases, schema cases, the sample |

### Not built

- A way to enlist a second `DbContext`, per-tenant contexts, CDC mode, retention jobs, migrations beyond the create script.
- Providers other than SQL Server and PostgreSQL. Native AOT and trimming (EF Core does not support them).
- Savepoints, `[Idempotent]` receipts and the `dotnet sinew store` commands described on the design pages.

### Verification status (2026-12-06, Windows, SDKs 10.0.x and 11.0.x)

| Check | Status |
|---|---|
| Conformance kit and EF Core tests, PostgreSQL 17.6 (Testcontainers) | Pass on net10.0 and net11.0 |
| Same, SQL Server on LocalDB (SQL Server 2022 engine) | Pass on net10.0 and net11.0; also with `READ_COMMITTED_SNAPSHOT` on (net10.0) |
| Mutation check of the SQL Server sequence step | With the step disabled the conformance and joined tests fail |
| Not verified | SQL Server editions other than LocalDB and the 2022 Linux container (the container runs in CI on Ubuntu, `SINEW_ACCEPT_MSSQL_EULA=Y`, since 2026-12-07), Azure SQL, availability groups and standbys, any throughput on either provider, `TransactionScope` and raw `DbTransaction` on SQL Server, PostgreSQL other than 17.6. CI has no SQL Server source until the maintainers decide about the licence terms |
| Key abstraction (`Sinew.Messaging`) | `IMessageKeyProvider` (async: current key ID for a contract and tenant; key by ID), `MessageKey` (256-bit key and ID, never printed), `StaticMessageKeyProvider`, `ConfigurationMessageKeyProvider` (`CurrentKeyId`, `Keys:{id}`, re-read on every call) |
| Envelope | `EnvelopeHeader.Encryption` (`PayloadEncryption`: key ID, algorithm `A256GCM`, scheme version 1) as extension attributes `sinewencalg`, `sinewenckeyid`, `sinewencver`. Encrypted envelopes use format version 2 (`EnvelopeFormat.EncryptedVersion`); plaintext envelopes are unchanged at version 1. Golden files for both |
| Serializer | `SerializeAsync` and `DeserializeAsync`; `MessageSerializerOptions.KeyProvider`; the synchronous `Serialize` throws for an encrypted contract and `Deserialize` refuses an encrypted message. Associated data binds key ID, algorithm, scheme version, message ID (as text), contract name and version, and tenant. Payload hash is over the ciphertext |
| Registration | `AddContract<T>(..., encrypt: true)`, `ContractRegistryBuilder.Add(..., encrypt: true)`, `SinewMessagingBuilder.UseKeyProvider`. A service with an encrypted contract and no provider fails at registration |
| Attributes (`Sinew.Abstractions`) | `[Encrypted]` on the message type encrypts the contract on every registration path, whatever `encrypt` says, and is inherited. `[PersonalData]` on a property is a label only. Tests: `EncryptedAttributeTests`, on net10.0 and net11.0 on 2026-12-23 |
| Analyzer | `SNW0601` (warning) with the code fix "Add [Encrypted]": a message that leaves the process has a `[PersonalData]` property and is not `[Encrypted]`. It does not see `encrypt: true`. Tests: `PersonalDataWithoutEncryptionAnalyzerTests`, `AddEncryptedAttributeCodeFixTests` |
| Reject reasons | `EncryptionRequired`, `UnknownKey`, `DecryptFailed`; a provider exception propagates so the transport redelivers |
| Stager and consumer | One-line change each: the stager calls `SerializeAsync`, the consumer calls `DeserializeAsync` |
| Tests | 192 in `Sinew.Messaging.Tests` (unit, CsCheck properties with a fixed seed, in-memory end to end, golden files, a capturing logger for log content, compiled doc samples) and 5 on PostgreSQL that search the stored row, the relay's bytes and the inbox record as raw bytes |

### Not built

- AWS KMS and Google Cloud KMS providers; per-tenant key catalog; wrapped data keys in the library; the crypto-shredding workflow. The Azure Key Vault provider is a separate package: see "Azure Key Vault key provider (M9)" below.
- Redaction or masking of `[PersonalData]` properties.
- A per-key message counter metric. The rotation rule (2^30 messages per key) is the operator's to enforce until it exists.
- Field-level encryption.

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with PostgreSQL 17.6)

`dotnet build Sinew.slnx -c Release` has 0 warnings. `dotnet test --solution Sinew.slnx -c Release` passes on `net10.0` and `net11.0`. The docs build and the sample check pass. **Not verified:** an independent cryptography review of the design and code; FIPS-mode platform crypto; any remote key service; throughput and latency (no benchmark was run); Native AOT publish of the messaging package with the new code.

## Azure Key Vault key provider (M9)

`Sinew.Messaging.KeyVault` supplies message-encryption keys that are wrapped by an Azure Key Vault key. Decisions, limits and what is not verified: [ADR M9](../adr/M9-azure-key-vault-key-provider.md), **Accepted** by the product owner on 2026-12-07. Guide: [Key Vault key provider](../guide/security/key-vault.md).

## String identity and wire profiles (roadmap 1.6)

Decisions and options: [ADR M8](../adr/M8-string-identity-and-wire-profiles.md). User page: [wire profiles and interop](../guide/messaging/wire-profiles-and-interop.md). Built and merged.

### Built and tested

| Area | What exists |
|---|---|
| Package | `Sinew.Messaging.KeyVault` (`src/Providers`): `KeyVaultMessageKeyProvider`, `KeyVaultKeyProviderOptions`, `KeyVaultKeyProviderException`, `KeyVaultRegistration.UseKeyVaultKeyProvider`. Depends on `Azure.Security.KeyVault.Keys` 4.10.2 and `Azure.Identity` 1.21.0 |
| Key model | A catalog in configuration: `Keys:{id}` holds a data key wrapped by the Key Vault key (`sinew-kv1\|RSA-OAEP-256\|{versioned key URI}\|{base64}`), `CurrentKeyId` names the key for new messages. `CreateWrappedKeyAsync` makes one |
| Authentication | `DefaultAzureCredential` only (optional `ManagedIdentityClientId`); no public member accepts a secret or a credential |
| Cache | Absolute lifetime (default 15 minutes, at most 24 hours), capacity (default 64, at most 4096, oldest dropped), single-flight unwrap with its own timeout (default 30 s); no stale-if-error |
| Rotation | Data key: new wrapped key, then `CurrentKeyId`. Key Vault key: new version used for data keys created afterwards; older versions unwrap the keys they wrapped |
| Failure | Outage, timeout, refusal, altered or foreign wrapped value, wrong length: `KeyVaultKeyProviderException`; the send fails or the message is redelivered. Unknown ID: `null` (`UnknownKey`) |
| Start-up | `VerifyOnStartup` (on by default) and public `CheckAsync` |
| Metrics | `sinew.keyvault.calls` (`sinew.keyvault.operation`, `sinew.keyvault.outcome`), `sinew.keyvault.cache.hits` |
| Tests | 62 per target framework in `Sinew.Messaging.KeyVault.Tests`, against a fake `CryptographyClient` subclass: round trip through `MessageSerializer`, rotation, cache, outage, tamper, token checks, log content, metrics, registration, start-up check, compiled doc samples |

### Not built

- Re-wrapping data keys under a newer Key Vault key version, so an old version cannot be retired while messages under its data keys exist.
- Automatic data-key creation; a catalog stored by the library (Key Vault secret, blob, table).
- A `TokenCredential` overload, sovereign clouds, Managed HSM `A256KW` keys, per-tenant keys.
- A circuit breaker for a long outage; a duration histogram.

### Verification status (2026-12-06, Windows, SDKs 10.0.115 and 11.0.100)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings |
| Tests of this package | 62 per target framework; see the branch for the run of the whole solution |
| Mutation checks | Removing the vault host check and returning a zero key on an unwrap failure each made tests fail; both reverted |
| Not verified | **Any real Key Vault** (no emulator exists; the fake encodes this reading of the SDK's documentation); an independent cryptography review; Native AOT and trimming with the Azure SDK; sovereign clouds; FIPS mode; throughput, latency and Key Vault throttling |

## Direct publish, messaging telemetry and Entra app-only callers (roadmap 1.9)

Decisions and options: [ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), **Accepted** on 2026-12-07. User pages: [direct publish](../guide/messaging/direct-publish.md), [messaging telemetry](../guide/messaging/telemetry.md), [Entra app-only callers](../guide/security/entra-app-only.md). Built and merged.

### Built and tested

| Area | What exists |
|---|---|
| Direct publish (SG-12) | `IDirectPublisher.PublishAsync` and `SinewMessagingBuilder.PublishDirect(destination)`: serialise, apply the route's wire profile, send a batch of one through a cached sender, return when the broker accepts. A send failure is thrown as the transport threw it; nothing is kept. A delayed message, a message the profile cannot write, a missing contract and a cancelled token fail with nothing sent. Tenant of the caller copied. Counter `sinew.direct.publish` (`messaging.destination.name`, `sinew.outcome`). Span `publish {destination}`. No atomicity with a database write |
| Span tags (SG-13) | `messaging.message.id`, `messaging.message.conversation_id` (correlation ID), `sinew.business_key.*` and `sinew.producer` on `create`, `publish` and `process`. The delivery count stays `sinew.attempt` |
| Trace context property (SG-13) | `ConfigureTraceContext` with `TraceContextOptions.TraceParentProperty` and `TraceStateProperty` (null drops the state). A decorator around every route profile renames on write and reads back; the stored envelope keeps `traceparent`. The relay span links from the stored envelope. A message that already writes the chosen name is refused at staging |
| Log scope (SG-13) | `MessageId`, `CorrelationId` and `Consumer` around the handlers the consumer host runs (`EventDelivery`); `MessageId` and `CorrelationId` around a direct publish's send. The business key is left out |
| Relay gauges (roadmap 0.7) | `sinew.relay.leases.held`, `sinew.relay.shards.backing_off`, `sinew.relay.cycle.age`, read from the status the health check uses |
| Entra app-only (SG-14) | `AddSinewEntraAppOnly` with `EntraAppOnlyOptions.AllowedApplications` and `ReportOnly` in `Sinew.AspNetCore`. No `scp` claim (also under its mapped URI), `idtyp` absent or `app`, `azp` or `appid` on the list (case ignored) gives a service caller; otherwise no caller (403). Report-only logs, counts (`sinew.entra.app_only.denied`, `sinew.mode`, `sinew.reason`) and lets the call through. Claims only; no new package |
| Tests | `DirectPublishTests` (13), `TraceTagTests` (5), `TraceContextPropertyTests` (14, four of them theory rows), `CorrelationScopeTests` (3), `RelayGaugeTests` (4) in `Sinew.Messaging.Tests`; `TraceContextTests` (2) in `Sinew.Interop.Tests`; `EntraAppOnlyTests` (21 including theory cases) in `Sinew.AspNetCore.Tests`. Compiled samples in `samples/DocSamples` (`DirectPublish.cs`, `Telemetry.cs`, `EntraAppOnly.cs`) are built, not run |

### Not built

- Outbox backlog and oldest-age gauges (they need a new store query in every store), consumer gauges (in-flight, lag), the `settle` span and saga spans. Roadmap 0.7 keeps them open.
- A producer name on the producing span that matches a plain-properties profile's `ProducerName` (the profile interface cannot report it), and `baggage`.
- A log scope for a handler registered directly on a `MessageConsumer`.
- Tenant, app-role and issuer checks in the Entra option; use a route policy for them.
- Batching, ordering across processes and retry for a direct publish.

### Verification status (2026-12-07, Windows, SDKs 10.0.115 and 11.0.100)

| Check | Status |
|---|---|
| Build, Release, whole solution | 0 warnings, 0 errors |
| Tests, whole solution, `net10.0` and `net11.0` | One run: all passed except one failure in `Sinew.Transport.AzureStorageQueues.Tests` on `net10.0`, which passed on a rerun of that project (162 of 162). This work did not touch that project; the failing test was not identified |
| Locked restore (`GITHUB_ACTIONS=true dotnet restore Sinew.slnx`) and `node docs/scripts/check-samples.mjs` | Pass. The docs site build (`npm --prefix docs run build`, dead-link check) was not run: `docs/node_modules` is not installed |
| Not verified | **A real broker** (including Service Bus reading `Diagnostic-Id`); **a real Entra token or tenant** (claims were simulated by a test authentication handler); Native AOT and trimming of the new code; any measurement of cost |

## Consumer lifecycle (roadmap 1.7 and 0.3)

Decisions and options: [ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md), **Accepted** on 2026-12-07. User page: [consumer lifecycle](../guide/messaging/consumer-lifecycle.md). 

### Built and tested

| Area | What exists |
|---|---|
| Lifecycle (SG-11) | Validate, dedupe, handler, commit, `OnSucceeded`, settle, in that order; the consumer returns the decision and the transport settles, so no user code runs after settlement. `OnSucceeded` runs after the transaction is closed, also for an inbox duplicate (`IsDuplicate`). `OnFailed` runs before an abandon or a reject and cannot change it; its failure is logged and counted |
| Settlement details (SG-08) | `SettlementDecision.Description` and `Properties`, additive overloads, `IReceivedMessage.SettleAsync` as a default interface member. The in-memory transport records them (`Settlements`, `Rejected`); Storage Queues documents that it cannot. A lost lock at settlement is counted and logged. Kit cases `CK_T04_settlement_details_do_not_change_the_outcome` and `CK_T04_host_settlement_with_details_settles_the_message` |
| Lease renewal | `HookLeaseRenewInterval` (10 s): one renewal when a hook starts, then on a `PeriodicTimer`; a failed renewal is logged. The ceiling is the transport's |
| Failure policy (SG-10) | `IFailurePolicy`, `FailurePolicies.ExponentialRetry`, `BrokerManaged`, `Custom`; the legacy `MaxDeliveryAttempts` and delay settings build the default |
| Store-less (SG-09) | `UseMessageStore = false` on `MessageConsumerOptions` and `SubscriptionOptions`; no transaction or inbox; staging and scoped store work fail with a named error; store-needing dedupe refused at configuration |
| Quarantine store | `IQuarantineTransaction` (add, list, get, resolve) and `QuarantineStoreConformanceTests` (13 cases, opt-in like receipts); implemented by the in-memory and PostgreSQL stores (new `quarantine` table, partial unique index on active rows) |
| Quarantine in the consumer | `QuarantineRejected`: a reject is written after `OnFailed`, in its own transaction; a write failure propagates and the message is not rejected; checked at host start |
| Replay | `QuarantineService` (`ListAsync`, `GetAsync`, `ReplayAsync`, `DiscardAsync`) registered in DI; replay runs the stored message through the subscription's consumer. Operator-only: it checks no caller. `QuarantineQuery.Tenant` narrows a listing in all three stores (conformance case `Quarantine_list_filters_by_tenant`); it is a filter, not an access check |
| Metrics | `sinew.consumer.hook.failures`, `sinew.quarantine.added`, `sinew.quarantine.resolved` |
| Tests | `Lifecycle` tests in `Sinew.Messaging.Tests` (settlement, hooks, policies, store-less, quarantine consumer and service, host), quarantine conformance for both stores, a Storage Queues lost-lock test, and `DocSamples.Tests` for the policy sample |

### Not built

- A CLI command for list, replay and discard.
- Parking an ordering key behind a retried message.
- A transport that records settlement details (Service Bus is not built).

### Verification status

See the report of the build that produced this section; the commands are `dotnet build Sinew.slnx -c Release`, `dotnet test --solution Sinew.slnx -c Release`, `node docs/scripts/check-samples.mjs` and `GITHUB_ACTIONS=true dotnet restore Sinew.slnx`. The Storage Queues lost-lock test describes behaviour that already existed and was not written red first. **Not verified:** any real broker, Native AOT of the new code, any benchmark.

## Batch processing and ordered consumption (roadmap 2.1 and 2.2)

Branch `wt/batching-ordering`. Decisions and options: [ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md), **Accepted** on 2026-12-07. User pages: [batch processing](../guide/messaging/batch-processing.md), [ordered processing](../guide/messaging/ordered-processing.md).

### Built and tested

| Area | What exists |
|---|---|
| Batch handler | `IBatchHandler<T>`, `MessageBatch<T>`, `BatchItem<T>`; `MessageConsumer.HandleBatch` and `OnBatchAsync`. One store transaction holds inbox records (in ID order), handler writes and staged messages; settlement per message; isolation reruns each message alone (`IsolateBatchFailures`, default on). `[Access]` on the contract is checked once per batch (added 2026-12-23) |
| Batch handler registration | The generated module registers the `IBatchHandler<T>` classes of its project with the lifetime from `[HandlerLifetime]`; a registration without a key is used instead. `SNW0018` for two handlers of one contract. Tests: `BatchHandlerTests`, `DiscoveredBatchHandlerTests`, `IncrementalityTests`, on net10.0 and net11.0 on 2026-12-23 (Windows, SDKs 10.0.116 and 11.0.101) |
| Batch subscription | `SubscribeBatch<T>` with `BatchOptions` (`MaxSize`, `MaxWait`, `MaxConcurrentBatches`, `IsolateFailures`, `LeaseRenewInterval`); size and time triggers; per-tenant batches; `MaxBatchSize` capability checked at host start; `MaxInFlight` refused |
| Leases | `LeaseKeeper`: one loop renews every held message |
| Telemetry | One `process` span per batch with links; `sinew.batch.size`, `.wait`, `.duration`, `.isolations` |
| Ordered subscription | `SubscriptionOptions.OrderedByKey`; `OrderedMessageSink` (per-key lanes, retry in place holding the key, hold after a consumer exception); host fails at start when `Ordering` is `None`; refused with batches and with `BrokerManaged`; `sinew.ordered.retries`, `.wait`, `.interrupted` |
| In-memory transport | Declares `SingleActiveConsumer`; one receiver per ordered queue; rewinds after a sink failure |
| Conformance | `CK_T06`: an ordered subscription is refused or delivers in send order |
| Tests | Unit, host and sample tests for both features; property tests (`Category=Property`, fixed seeds): batch atomicity, ordering per key under random failure and parallelism, relay first-delivery order under random send faults with relay switching and 1 to 4 shards, key-to-shard mapping |
| Docs | The two guide pages, ADR M13, compiled samples in `tests/Sinew.Messaging.Tests/DocSamples`, metrics reference |

### Found by the tests

- A property test showed that releasing an ordered key at once after a consumer exception lets a later message finish first. Fixed by holding the key until the failed message returns or `RetryMaxDelay` passes.
- A mutation of the relay (accepting up to the last failed index instead of the first) makes the relay property test fail.

### Not built

- Item-level reject, ordered batches, per-message spans, `[Batch]`, `[Dedupe]` (recommended against on 2026-12-23, not reviewed: ADR M13, addendum).
- A limit for Storage Queues' `MaxBatchSize`. (`SenderDescriptor.Ordered` is set by `KeepOrder(destination)` since 2026-12-23; tests: `OrderedDestinationTests`.)
- Ordering across processes (depends on the transport).
- Any real broker, including Service Bus.

### Verification status

See the report of the build that produced this section. **Not verified:** any real broker, Native AOT of the new code, any benchmark.

## Retention, observability gauges and receiver supervision (roadmap 0.2, 0.3 and 0.7)

Decisions and options: [ADR M14](../adr/M14-retention-and-receiver-supervision.md), **Accepted** on 2026-12-07. User pages: [retention](../guide/messaging/retention.md), [consumer host](../guide/messaging/consumer-host.md#receiver-restart), [messaging telemetry](../guide/messaging/telemetry.md). Built and merged.

### Built and tested

| Area | What exists |
|---|---|
| Retention SPI | `IRetentionStore` (sent outbox, inbox, resolved quarantine, expired receipts; minimum age and row limit each) and `IOutboxBacklogStore`, both optional, tested with `is`. `RetentionStoreConformanceTests` (opt-in) covers strictly-older, never deleting unsent rows or active records, the inbox window and boundary, an open transaction, row limits, concurrent deleters, argument checks and the backlog query |
| Stores | In-memory, PostgreSQL (`FOR UPDATE SKIP LOCKED`), EF Core on SQL Server (`ROWLOCK, UPDLOCK, READPAST`) and PostgreSQL. The kit passes on all of them, against PostgreSQL in Docker and SQL Server on LocalDB |
| Retention loop | `UseRetention` and `RetentionOptions`: per-kind ages, batch size, batches per cycle, interval; off except expired receipts; the inbox window has a one-hour minimum; one failing kind does not stop the others; a store without `IRetentionStore` fails at start. Metrics `sinew.retention.deleted` and `sinew.retention.failures` |
| PostgreSQL schema | `outbox.sent_at`, `quarantine.resolved_by`, `quarantine.resolution_note`, three indexes, added by guarded statements. Version stays 3. A test upgrades the old layout |
| Quarantine audit | `ReplayAsync(id, actor)` and `DiscardAsync(id, actor, note)`; the store records who, when and the outcome; a blank actor is refused |
| EF Core quarantine | `IQuarantineTransaction` on the EF Core store, the `quarantine` entity and the owned DDL, with the quarantine kit on both providers |
| Receiver restart | `IFaultReportingReceiver`, `SupervisedReceiver` with doubling backoff and a reset after a healthy run, `ReceiverMonitor`, `ReceiversHealthCheck`, `sinew.receiver.restarts` and `sinew.receiver.running`. Tests use a transport that kills a receiver and refuses creations |
| Gauges | `sinew.outbox.backlog`, `sinew.outbox.oldest_age` (sampled), `sinew.consumer.in_flight`, `sinew.consumer.backlog` (sampled, `IBacklogReportingReceiver`; Storage Queues implements it) |
| Spans | `TransportActivities.StartSettle` (in-memory and Storage Queues call it), `saga {name}` per attempt |
| Baggage | `TraceContextOptions.PropagateBaggage`, off by default |

### Not built

- A wire-profile producer name on the producing span (needs an additive `IWireProfile` member; see the ADR).
- Settle spans and consumer backlog for Service Bus (that transport is built elsewhere).
- Partitioned tables as a way to delete, a retention window per tenant, and a wall-clock cap on a cycle.
- Retention for DynamoDB, which does not exist.
- A test that makes the Storage Queues receiver report a fault.
- Giving up after n restarts of a receiver.

### Verification status

See the report of the build that produced this section. The commands are `dotnet build Sinew.slnx -c Release`, `dotnet test --solution Sinew.slnx -c Release`, `node docs/scripts/check-samples.mjs` and `GITHUB_ACTIONS=true dotnet restore Sinew.slnx`. **Not verified:** any real broker, a SQL Server edition other than LocalDB, deletion on a table of millions of rows, Native AOT of the new code, any benchmark.

## Interop acceptance suite (roadmap 1.10)

Built on `wt/interop-acceptance`, not merged. User page: [Interop acceptance suite](../guide/messaging/interop-acceptance.md). **Every fixture is synthetic and no message recorded from a real system has been tested.**

### Built and tested

| Item | Detail |
|---|---|
| Golden messages in both directions | `BrokerGoldenMessageTests`: a non-Sinew SDK reader sees plain string properties, subject, correlation ID, JSON body and no `ce_*` or `sinew.*` property; the `{}` body rule on and off; a partner-written message is read and completed; ID, correlation ID and business key survive the trip through the transport |
| Subscription-filter routing | `SubscriptionFilterRoutingTests` with `SqlFilterPredicate`, a SQL-filter-style evaluator **in the test project** (not the broker's; 30 cases in `SqlFilterPredicateTests`). The fake namespace has no filters |
| Dead-letter contract and complete-last ordering | `BrokerSettlementTests` (receiver over the fake namespace) and `FunctionsAdapterAcceptanceTests` (adapter over a recording actions object): reason, description and properties; unknown contract, no handler, refusal, retries exhausted, invalid envelope; `OnSucceeded` runs while the message is locked; nothing runs after settlement |
| One receiver under Functions | A worker with `RunReceivers = false` opens no receiver on the fake client and settles only through the actions; a control with receivers on does open one |
| Fixture folders and loader | `Fixtures/Synthetic` (7 files named `SYNTHETIC-*`), `Fixtures/Recorded` (empty, with a README and `profile.example.json`), `RecordedFixtureTests` (skips with a reason while the folder is empty), `FixtureLoaderTests` (the loader finds, renames, refuses and fails as documented). `SINEW_INTEROP_RECORDED_DIR` adds a folder |
| Tests | `Sinew.Interop.Tests`: 109 per target framework (108 run, 1 skipped: the recorded-fixture placeholder), up from 35. One new defect test in `Sinew.Transport.AzureServiceBus.Tests` |
| Package changes | `Sinew.Interop.Tests` now references the Service Bus transport and the Functions adapter and links the transport tests' fake files. Its lock file changed. No new package; every package was already pinned |

Most tests **characterise** behaviour of tiers 1.6 to 1.8 and passed when first written; the page says so per case.

### Found by the tests

- **A typed timestamp application property lost its time.** `ServiceBusMessageMapping` converted a `DateTime` or `DateTimeOffset` with `Convert.ToString`, giving month-first text with no fraction and no zone. A plain-properties timestamp written as an AMQP timestamp lost its milliseconds and an offset was not converted to UTC. Fixed to round-trip UTC text; seen failing in `ReceiverTests` and in the golden-message tests first.

### Not built

- Any recording from a real system, a run against a real Service Bus namespace (the emulator has run, see the Service Bus section), and a run in a Functions host.
- A fixture format for the write direction: a recorded fixture checks the profile's read side only (no payload decode, no handler, no check of what Sinew writes against a partner's rules).
- Handlers in the Functions worker test (handler discovery needs the generator, which the interop project does not reference), so that test shows who settled, with a `NoHandler` rejection.

### Verification status (2026-12-07, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop running)

`dotnet build Sinew.slnx -c Release` has 0 warnings. `dotnet test --solution Sinew.slnx -c Release` passed on `net10.0` and `net11.0`: 4830 tests, 0 failed, 266 skipped (package, environment-gated and the recorded-fixture placeholder). The interop project was run six times in a row without a failure. **Not verified:** a real recording, the emulator, a real namespace, a Functions host, the broker's own filter evaluation.

## Production hardening

Branch `wt/hardening`. Supply-chain and release-readiness work for the [1.0 gates](v1-plan.md#release-gates-for-10) 5 (Native AOT and trimming) and 9 (supply chain). No behaviour changed.

### Package lock files

- Every project commits `packages.lock.json` (`RestorePackagesWithLockFile` in `Directory.Build.props`), 41 files. `LockFileTests` fails when a project has none or when a multi-targeted project's file lacks the `net11.0` graph.
- CI restores in locked mode (`RestoreLockedMode`, set when `GITHUB_ACTIONS` is `true`). It is off when the .NET 11 SDK is missing, because an SDK 10 restore has a different target framework set (`NU1004`); the `.NET 10 SDK only` job therefore restores unlocked by design.
- The Native AOT samples list `RuntimeIdentifiers` so their lock files record `linux-x64` and `win-x64`. A publish with `-r` on the command line fails the locked restore of the referenced projects, so CI publishes without `-r`.
- A restore with only the .NET 10 SDK rewrites the lock files without the `net11.0` graph. This is a local-workflow hazard, not prevented by tooling; the procedure is in [CONTRIBUTING](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md).
- Verified: a locked restore of the whole solution (`GITHUB_ACTIONS=true`, SDK 11.0.100) and of the AOT sample publish succeed; an SDK 10.0.115 restore in locked mode fails as described above, which is why the condition exists. Dependabot does not keep the lock files consistent (seen on 2026-12-31): its NuGet pull requests leave out projects that reference the package through another project, so the locked restore fails with `NU1004`. Take such an update by hand with the procedure in CONTRIBUTING.

### Native AOT and trimming of the messaging packages

`samples/MessagingAot` references `Sinew.Messaging`, `Sinew.Transport.InMemory`, `Sinew.Store.PostgreSql` and `Sinew.Transport.AzureStorageQueues`, publishes with Native AOT and runs five checks, with the exit code as the result:

| Check | Needs |
|---|---|
| Outbox, relay, in-memory transport, consumer, inbox, in-memory store | nothing |
| PostgreSQL store reaches the socket on a closed port (a trimming failure would throw something else first) | nothing |
| Storage Queues transport reaches the socket on a closed port | nothing |
| Outbox, relay, in-memory transport, consumer and inbox on the PostgreSQL store | PostgreSQL (`MESSAGINGAOT_POSTGRES`) |
| Outbox, relay, Storage Queues transport, consumer and in-memory inbox | Azurite or a storage account (`MESSAGINGAOT_STORAGE`) |

Result (2026-12-06, Windows 11 x64, SDK 11.0.100 building `net10.0`, ILCompiler 10.0.15, PostgreSQL 17.6 and Azurite 3.38.0 in Docker): the Native AOT publish has 0 warnings with `TrimmerSingleWarn=false` (every warning shown, none from Sinew, Npgsql or the Azure SDK), and all five checks pass. A trimmed, JIT-compiled publish (`-p:SinewTrimmedPublish=true`, `PublishTrimmed`) has 0 warnings and passes the same checks. `Sinew.Messaging`, `Sinew.Transport.InMemory`, `Sinew.Store.PostgreSql` and `Sinew.Transport.AzureStorageQueues` now set `IsTrimmable` as well as `IsAotCompatible`; `AotClaimTests` fails if a claim is dropped from these or added to a package that has no run behind it. `Sinew.AspNetCore` is covered by `samples/ShopApi`, which CI publishes and runs.

CI (`native-aot` job) publishes and runs the sample without services, then with PostgreSQL and Azurite containers pinned by digest, then the trimmed variant. The Linux job has not run yet on this branch.

What the run does not show:

- Only the code paths the checks reach. Not covered: PostgreSQL types the sample does not use, Storage Queues XML responses beyond create, send and receive, sagas, scheduling, recurring schedules, idempotency receipts, the health checks, `Subscribe` and the hosted services (`UseHost`), and key providers other than the static one. Encryption with `[Encrypted]` is covered since 2026-12-23.
- `net11.0`: the sample built `net10.0` only when this was written. The AOT runs on `net10.0` and `net11.0`, on Windows and Linux, are in [Production hardening](#production-hardening).
- Linux and macOS: the publish ran on win-x64 locally. The Linux run is the CI job.
- `Sinew.Store.EntityFrameworkCore` does not claim AOT or trimming (EF Core does not support them); `Sinew.Compat.MediatR`, `Sinew.Testing` and `Sinew.Testing.Conformance` do not claim it either.

### Package metadata and release readiness

`Sinew.Repository.Tests` reads the project files always and the packed packages when `SINEW_PACKAGES_DIR` names a folder from `dotnet pack` (the CI `pack` job and the release `test` job set it). It publishes nothing and creates no tag.

| Check | How |
|---|---|
| Description, licence expression `Apache-2.0`, README, icon, authors, project and repository URL on every package | `PackageMetadataTests` (project files) and `PackageContentTests` (the nuspec of each of the 13 packages) |
| One package per packable project, one shared version, `Sinew.*` dependencies at that version | `PackageContentTests` |
| Assembly and XML documentation for every target framework (`net10.0`, `net11.0`); `Sinew.Tool` has its tool layout | `PackageContentTests` |
| Symbol package: a `.snupkg` next to every `.nupkg` with a portable PDB for every assembly (the PDBs are not embedded in the assemblies; `EmbedUntrackedSources` embeds generated sources). No SourceLink: the owner decided to ship 1.0 without it and keep the SHA-256 repository | `PackageContentTests`, `PackageMetadataTests` |
| Deterministic build: `Deterministic`, and `ContinuousIntegrationBuild` in CI. The CI job packs twice, the second time after `git clean`, and compares the SHA-256 of every assembly in every package | `Packing_the_same_commit_twice_gives_identical_assemblies` |
| Package validation on; the baseline is the switch `SinewApiBaselineVersion` (empty until a version is published) | `PublicApiFreezeTests` (the switch is empty or a version, feeds the SDK property in one place, and no project sets another); the mechanism itself was run on a local feed ([release mechanics](release-mechanics.md)) |
| Public API files (`PublicAPI.Shipped.txt`, `PublicAPI.Unshipped.txt`) in every package project; only `Sinew.Tool` opts out. `Shipped` holds the surface and `Unshipped` is empty (API freeze, 2026-12-08) | `PackageMetadataTests`, `PublicApiFreezeTests` (header, no line in both files, review-page counts match `Shipped`) |
| The `aot` tag only on packages that set `IsAotCompatible` | `PackageMetadataTests`, `PackageContentTests` (the shared tag list used to put `aot` on all 13) |
| The `Sinew` package carries the generator, analyzers, code fixes and `buildTransitive` props; no package depends on a build or test package | `PackageContentTests` |
| A program built from the packed packages (not project references) dispatches through the packaged generator and resolves messaging, on `net10.0` and `net11.0`, with a private package cache | `ConsumerSmokeTests` |

Result (2026-12-06, Windows 11, SDK 11.0.100, 13 packages from `dotnet pack` at version `0.0.0-preview.0.52`): all pass, including the double pack with `GITHUB_ACTIONS=true` and the consumer smoke on both target frameworks. An earlier double pack differed in `Sinew.Analyzers.CodeFixes.dll` only because the first pack reused a stale non-CI build; after removing every `bin` and `obj` the packs were identical, which is why CI cleans between them.

Not verified: the CI job itself (it has not run); that nuget.org accepts the 64-character commit in the `repository` element (SHA-256 repository, nothing was pushed); that `dotnet nuget push *.nupkg` also pushes the matching `.snupkg` (documented NuGet behaviour, never run here); package signing, an SBOM and a real release run.

Known gaps:

- Every package ships the same repository `README.md`, written for the whole project. A package README of its own (what this package is, one example, its limits) would serve nuget.org better. Not written.
- `Sinew.Validation` does not claim Native AOT: no sample publishes it. Owner decision 2026-12-07; done: the project file sets `IsAotCompatible` to `false`, has no `aot` tag, and `AotClaimTests` lists it as not claiming. The trim and AOT analyzers stay on, so a new warning still fails the build, but a clean analyzer run is not a published run. `Sinew.Abstractions` is covered by the other samples.
- Nothing builds the packages on a machine without the repository (for example on Linux); the Linux `pack` job is the first such run.

### CI workflow review

| Finding | Action |
|---|---|
| Every external action is pinned to a full commit SHA with a version comment (11 distinct action references used 33 times, counted in the workflow files on 2026-12-07) | Kept; `WorkflowTests` fails on a tag or branch reference. Each SHA was checked against the tag in its comment through the GitHub API on 2026-12-07 and all 11 matched (see the not-verified list below). Floating tags can move, so this is a point-in-time check |
| Container images pulled by the new AOT smoke are pinned by digest | Added |
| All workflows declare `permissions: contents: read` at the top; `security-events: write`, `pages: write`, `id-token: write` and `contents: write` are per job and each has a reason (CodeQL upload, Pages deploy, the GitHub release) | Kept; `WorkflowTests` fails on a missing top-level block or a write permission at the top |
| `actions/checkout` kept the token in `.git/config` for later steps, including the `publish` job that holds `contents: write` | `persist-credentials: false` on all 13 checkouts |
| No job had a timeout (six hours by default) | `timeout-minutes` on every job that runs on a runner |
| The composite action `.github/actions/setup` was not covered by Dependabot, so its `setup-dotnet` pin would never be updated | Added to `directories` in `dependabot.yml` |
| `dependency-review.yml` only checked severity, while `engineering-standards.md` says it fails on a disallowed licence | `deny-licenses` for the licences the project forbids. A package with no licence data (`NOASSERTION`) is still not caught, and an allow-list was not used because the npm packages of the docs site would need the full list. **Not verified:** the action ran with this input |
| `release.yml` pushed packages without checking them | The `test` job now runs the package checks; `publish` needs it. The `nuget` environment still requires a reviewer; whether it also restricts tags to a protected pattern is a repository setting that is not in the files |
| `pull_request_target` and `workflow_run` are not used; `ci.yml` triggers on `pull_request`, so fork code gets no secrets | Kept; guarded by `WorkflowTests` |
| Not done: an egress-restricting runner hardening step. SBOM and build provenance attestation are now in `release.yml` (see Release readiness below); packages are deliberately not author-signed | Open, gate 9 of the 1.0 plan |
| String identity (SG-01, SG-02) | Message, correlation and causation IDs are `string` from `StageOptions` to the inbox and the saga and scheduler boundaries. 1 to 128 UTF-16 code units, no control characters, refused at staging with the limit in the message and never truncated; the default is a UUIDv7 in canonical text form. Envelope version 1 changed in place (golden files updated) |
| Stores | PostgreSQL schema version 3 (`message_id`, `recent_message_ids`, `timeout_id` as text; older versions fail with a "drop the schema" message). EF Core already used text, with a binary collation on SQL Server, and now has an ordinal change-tracker comparer for the outbox keys. The in-memory store enforces a unique (tenant, message ID) at commit. Kit cases CK_S20 (exact, case-sensitive IDs), CK_S21 (unique in tenant), CK_S22 and CK_S23 (inbox replace) |
| Business key (SG-02) | `BusinessKey(Name, Value)`, `[BusinessKey]` on a property, `StageOptions.BusinessKey`, inherited by messages a handler stages, `ConsumeContext.BusinessKey`, span tags `sinew.business_key.name` and `.value`, envelope attributes `businesskeyname` and `businesskey`. `claimcheck` pointer attribute (carried, never resolved) |
| Contract names (SG-04) | Outbound names enforced lower case; `inboundOnly: true` allows any case and cannot be staged |
| Wire profiles (SG-03) | `IWireProfile`, `WireProfiles` (default plus per destination), `UseWireProfile(profile)` and `UseWireProfile(destination, profile)`, `CloudEventsWireProfile` as the default. The stager validates, the relay writes, the consumer reads. The in-memory transport carries the native message ID, correlation ID, subject and content type |
| `Sinew.Interop` (SG-03, SG-04, SG-05) | `PlainPropertiesProfile` and `PlainPropertiesOptions`: configurable property names, native-plus-property writes, subject as the operation, producer name from configuration, ordered type sources with an error on conflict, `{}` for an empty body (opt in), claim check pointer as a property, body plus pointer refused, encrypted contracts and unmapped tenants refused at staging |
| Changed payload under one ID | `DedupeStrategies.InboxAcceptingChangedPayload`, with `InboxEntry.ReplaceOnConflict` and `InboxOutcome.Replaced` in all three stores. The default still refuses with `IdConflict` |
| Tests | `Sinew.Interop.Tests`: 35 per target framework (27 profile unit tests and 8 acceptance tests with **synthetic** fixtures). Messaging, kit, store and transport tests extended; see the ADR for the counts and the verification line |

### Not built

- Profiles for other formats (MassTransit, NServiceBus, Wolverine envelopes).
- Native fields on the Azure Storage Queues transport (ignored there) and any Service Bus work (SG-06).
- An upgrade script from PostgreSQL schema version 1 or 2.
- A generated reader for `[BusinessKey]`; it uses reflection per staged message.
- The acceptance suite against recordings from a real system (roadmap 1.10).

### Verification status (2026-12-06, Windows, SDKs 10.0.x and 11.0.x, Docker Desktop, SQL Server LocalDB)

`dotnet build Sinew.slnx -c Release` has 0 warnings. `dotnet test --solution Sinew.slnx -c Release` passes on `net10.0` and `net11.0` with PostgreSQL 17 in a container and SQL Server on LocalDB (`SINEW_TEST_SQLSERVER`); the EF Core tests also pass with read-committed snapshot on. **Not verified:** any recorded message from a real system, broker-side filters, Native AOT of the new code, any benchmark, editions of SQL Server other than LocalDB.

## Aspire e-commerce sample (roadmap D5)

### Built

| Area | What exists |
|---|---|
| `samples/AspireShop` | AppHost (PostgreSQL and Azurite containers, three services), `ServiceDefaults` (OpenTelemetry, health endpoints, development sign-in), `Common` (messaging setup, contracts), `OrderApi`, `Inventory`, `Notifications` |
| Features shown | Outbox and relay through `UseHost`, consumer host, retry and quarantine with replay endpoints, scheduled messages, batch handler, encrypted bodies (random development key; Key Vault by configuration only), order saga with a timeout, retention, health checks, `Sinew` traces and metrics, access policies, a resource authorizer, idempotent POST |
| `tests/AspireShop.Tests` | Headless tests over PostgreSQL and Azurite containers (Testcontainers, pinned images): one delivery, idempotent retry, refusals, quarantine then replay, the `sinew quarantine` tool (a real process) listing and replaying the same way, saga timeout, retention. Skipped with the reason when the containers do not start |
| Library change | `SinewMessagingBuilder.AddSagaTimeouts(destination)` with two tests |
| Docs | Sample README, the [guide page](../guide/samples/aspire-shop.md) (compiled snippets only, in the sample checker) and the [design page](../guide/samples/aspire-shop-design.md) (architecture, contracts, failure analysis, decisions, with three diagrams in `docs/public/diagrams/09a` to `09c`, no C# fences) |

### Not built

- Ordered processing: Storage Queues has no per-key order. Fan-out and a dead-letter queue are also absent for the same reason.
- Service Bus in the sample: its emulator licence is not open source, so the image is neither pulled nor referenced. The registration is shown as configuration from `DocSamples`.
- A Key Vault run, a saga that the consumer host and `QuarantineService` manage, and a net11.0 build of the sample.

### Verification status (2026-12-07, Windows 11, Docker Desktop)

The AppHost was started and every scenario was driven over HTTP: confirmed order, stock reserved once, an idempotent repeat, a quarantined unknown SKU replayed to confirmed, an order cancelled with the reason `timeout`, a 404 for another user's order, 401 without credentials and 400 without a key. The six end-to-end tests passed in repeated runs. **Not verified:** a Linux run of the AppHost, any cloud, a real storage account, the dashboard's trace and metric pages, the skip path when Docker is missing, `net11.0`. The AppHost lock file is per platform (`RestoreLockedMode=false`); see the sample README.

## Release readiness (gates 1, 3, 9 and 10)

| Item | Where | Automated |
|---|---|---|
| Threat model, draft | `docs/engineering/threat-model.md` (14 findings F1 to F14) | No. Written, not independently reviewed. F5 fixed (`SagaState` setters internal, `SagaStateShapeTests`) |
| Dependency licence check | `tests/Sinew.Repository.Tests/LicenceTests.cs`, `build/licence-allowlist.json`, `docs/engineering/dependency-licences.md` | Yes, offline, from the NuGet cache. Fails in CI if a package is missing from the cache. Found three closed-source Microsoft packages and one package with no licence data |
| SBOM and provenance attestation | `release.yml`: SPDX SBOM from `sbom-tool` (pinned in `.config/dotnet-tools.json`); `attest` job (`id-token` and `attestations` write on that job only) attests the packages and the SBOM before `publish`. The `test` job first checks that the tagged commit is an ancestor of `origin/$RELEASE_BRANCH` (`develop` for now) and stops otherwise; `WorkflowTests` read the check from the text, and the shell logic was run once against a local SHA-256 repository | Yes, on `v*` tags only. Ran for every release candidate. Owner decision 2026-12-07: no author signing; consumers use `gh attestation verify` on the GitHub release files. Verified 2026-12-10, see below |
| Support policy and changelog | `SUPPORT.md`, `CHANGELOG.md`, `SupportPolicyTests` | Structure only |
| Public API review and freeze | `docs/engineering/public-api-review.md` (inventory refreshed, section F findings, section G the `byte[]` decision), `docs/engineering/release-mechanics.md` | The surface is enforced by the `RS0016` and `RS0017` build errors; review-page counts by `PublicApiFreezeTests`. Everything moved to `Shipped` on 2026-12-08 on `wt/api-freeze`; not frozen for consumers until the owner tags `v1.0.0-rc.1`, and the lines can move back until then |

**Attestation check (2026-12-10, gh 2.106.1, Windows).** All 35 attested files of `1.0.0-rc.1.3` (17 `.nupkg`, 17 `.snupkg`, `sinew.spdx.json`), downloaded from the GitHub release, pass `gh attestation verify --repo thomas-tran/sinew`: SLSA provenance v1, signed for `release.yml@refs/tags/v1.0.0-rc.1.3`, commit `050909f`, run 48413653907, GitHub-hosted runner, with a Rekor entry. `gh` was not signed in, so the bundle was read from the public attestations API (its `bundle_url`) and passed with `--bundle`; the signed-in path that fetches it itself was not run. A control run on the `gh` installer with its own `cli/cli` attestation passed the same way. Packages downloaded from nuget.org do not verify (checked: no attestation exists for their digests, and `gh` fails), because nuget.org adds `.signature.p7s` and so changes every package's digest. For `Sinew.Compat.MediatR` the nuget.org package and the release file have identical entries apart from that signature. The other 16 nuget.org packages of `1.0.0-rc.1.3` were built from `237b444`, the tag's first position: publishing skips a version nuget.org already has, so the re-runs after the tag moved did not replace them, while the GitHub release and the attestation came from the last run. Only the MediatR project file differs between the two commits, but the assemblies embed the commit, so these 16 match no attestation. The release workflow now stops when nuget.org has a version from another commit (`build/check-published-commit.sh`, in the `test` job before attesting and in `publish` before the key is fetched), and pushes without `--skip-duplicate`; run against the `1.0.0-rc.1.3` release files, the script flags those 16 packages and passes `Sinew.Compat.MediatR`. The workflow itself has not run with it yet.

**Not verified:** the release workflow end to end, `gh attestation verify` signed in, tag protection settings, not verified beyond a point-in-time check: the pinned action SHAs were re-fetched from the GitHub API on 2026-12-07 and all 11 distinct pins matched their tag comment (floating tags such as v4 can move).

## Failure behaviour matrix (release gates 2 and 3)

User page: [failure behaviour](../guide/operations/failure-behaviour.md). It holds the matrix (failure, what the framework does, delivery guarantee, what the operator sees, what you must do), the test behind each row, and what is not covered.

### Built and tested

| Item | What exists |
|---|---|
| Fault injection | `FaultInjectingStore` fails one named store operation a set number of times and forwards the rest. `LogCapture` and `ActivityCapture` collect logs and spans for assertions |
| Matrix tests | `ConsumerFailureTests` (8), `HostFailureTests` (4), `ClockSkewTests`, `RelayFailureTests` (7, including the multi-shard isolation cases) in `Sinew.Messaging.Tests`; `PostgreSqlFailureMatrixTests` (6, Docker); `SettlementFailureTests` for Service Bus (fake broker) and Storage Queues (Azurite); `BrokerOutageTests` for Storage Queues (2, Azurite behind `OutageProxy`) and Service Bus (3, fake namespace): a send outage keeps the event and sends it once after recovery, a receive outage leaves the message on the queue and delivers it once, an outage during handling redelivers. Rows already covered by an earlier test reference it by name and add nothing |
| Gate 3 | `NoSecretsInTelemetryTests` (6), Service Bus `ConnectionStringSecretTests`, `PostgreSqlConnectionSecretTests` |

### Not built

- No real Azure outage or database failover. Storage Queues is cut at the network level between the SDK and Azurite; Service Bus uses a switch on the fake namespace; one terminated connection stands in for a database failure.
- No clock-skew guard: a host whose clock disagrees with the database logs a warning and reports it (`ClockSkewProbe`), and keeps working.
- Relay shard isolation (the default policy) is tested with the in-memory store only; the per-shard catch is store-independent code. The PostgreSQL and EF Core tests that stage an unreadable row run with the [outbox quarantine](#outbox-quarantine-adr-m18) on.
- Handler exception text is logged and traced as written. `[BusinessKey]` values appear in span attributes by design.

## SQL assets (ADR M15)

Decisions and options: [ADR M15](../adr/M15-sql-assets.md), **Accepted** on 2026-12-07; implemented. User and design pages: [message store schema](../design/message-store-schema.md), [PostgreSQL message store](../guide/stores/postgresql-message-store.md), [Entity Framework Core store](../guide/stores/entity-framework-core.md).

### Built and tested

| Item | What exists |
|---|---|
| Embedded scripts | The three schema scripts are `.sql` embedded resources with explicit names, loaded by an internal `SqlAssets` class in each store assembly. Tokens `{{schema}}`, `{{qschema}}`, `{{bin}}`; the schema name is validated before substitution. `Script()` and `EfCoreSchema.Script` are unchanged public API. DML stays in C# |
| Golden scripts | `scripts/sql/*.sql` for the default schema, with a README. Drift, leftover-token and resource-presence tests (also against the packed assembly); `SINEW_UPDATE_SQL=1` rewrites them. `.gitattributes` pins `*.sql` to LF. The release workflow attaches them to the release (never run) |
| Hardening | Dialect constructors validate the schema name. The EF Core scripts have the guarded quarantine `ALTER` statements, with an upgrade test on PostgreSQL and SQL Server |
| One store per schema | Owner rows `store.npgsql` and `store.efcore` in `schema_version`; each store refuses a schema that holds the other's, before committing. The `messaging` version row is unchanged |
| Docs | `docs/design/message-store-schema.md` rewritten to match the shipped DDL; the PostgreSQL store guide says schema version 3 |

### Not built

- A migration runner and numbered upgrade scripts (the rule for after the first release is in the ADR).
- Scripts for any schema name other than the default are rendered, not committed.
- A shared loader assembly: the two store assemblies each carry a small copy of the loader.

### Verification status (2026-12-08, Windows, SDKs 10.0.115 and 11.0.100, Docker Desktop with PostgreSQL 17.6 and SQL Server 2022)

Native AOT publish of `samples/MessagingAot` with the CI command: no warnings; the executable ran its checks without services and against PostgreSQL, loading the embedded script in native code. Details and limits are in the ADR. Not run when this was written: Linux, the trimmed non-AOT publish, the .NET 11 runtime for the AOT sample (Linux and .NET 11 have run since; see [Production hardening](#production-hardening)).


## Quarantine operator endpoints and CLI (ADR M16)

Decisions and options: [ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md), **Accepted** on 2026-12-09; implemented. User pages: [quarantine](../guide/durability/quarantine.md), [diagnostics](../guide/diagnostics.md).

### Built and tested

| Item | What exists |
|---|---|
| Endpoints | `MapSinewQuarantine(policy, pattern)` in `Sinew.AspNetCore`: list, read, replay, discard as `RequestDelegate` handlers with a source-generated JSON context. A blank policy throws; mapping without `AddSinewMessaging` throws. The actor is the `sub` claim, else the name identifier; replay and discard answer 403 without one. List and read never return the payload or envelope |
| CLI | `sinew quarantine list`, `show`, `replay`, `discard` with `--url`, filters, `--note`, `--json`, `--token-env`. The token comes only from an environment variable, is refused over http to a remote host, and redirects are not followed. Exit codes 0, 1 (the operation did not succeed), 2 (the tool could not do it) |
| CLI, many messages (added 2026-12-23) | `sinew quarantine replay --all` with the list filters, `--rate` (10 per second) and `--stop-after` (1 failure), one request per message, oldest first; `list --group` counts records with one consumer, reason and description ([ADR M16, addendum](../adr/M16-quarantine-operator-endpoints-and-cli.md#addendum-2026-12-23-many-messages-at-once)) |
| Tests | `QuarantineEndpointTests` (authorization of all four endpoints, filters, bounds, actor, replay outcomes), `QuarantineCommandTests` (requests, output, token rules, exit codes against a stand-in server), `QuarantineEndToEndTests` (the real tool against the real endpoints). A mutation check on `RequireAuthorization` and on the plain-http refusal failed the expected tests |
| Docs | Quarantine guide, diagnostics, threat model F1, [ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md), a compiled mapping sample in `samples/DocSamples/QuarantineAdmin.cs` |

### Not built

- Tenant scoping of operators, bulk discard, a replay endpoint for many records, a fingerprint of the exception.

### Not verified

A deployed service behind a real identity provider.

### Native AOT

`samples/ShopApi` now maps `MapSinewQuarantine` over the in-memory store and transport, seeds one record and calls the endpoints (9 added checks: list as operator, anonymous and without the role, a bad filter, read, read missing, replay for an unknown consumer, discard, discard again). On 2026-12-09 (Windows 11 x64, SDK 11.0.101 building `net10.0`, ILCompiler 10.0.16) the Native AOT publish had no warnings and the executable passed all 15 checks of the sample. Not run: the Linux job in CI.

The same sample now also calls `UseHost()` and `Subscribe(...)` and stages one message; the hosted relay and the hosted consumer deliver it to an `IEventHandler` before the sample exits. The run passed on 2026-12-09 (16 checks, exit code 0, no publish warnings). The store and transport there are in memory; the next paragraph covers PostgreSQL and Storage Queues under the host.

On 2026-12-10 `samples/MessagingAot` gained two checks that start the consumer host (`Host.CreateEmptyApplicationBuilder`, `UseHost()`, `Subscribe(...)`, an `IEventHandler` found by the generator), stage one event and wait for the handler: one with the PostgreSQL store and one with the Storage Queues transport. Both `samples/MessagingAot` and `samples/ShopApi` now target `net10.0` and `net11.0`, and the `native-aot` job in CI publishes and runs each for both (`-f net10.0` and `-f net11.0`, locked restore). Result (Windows 11 x64, SDK 11.0.101, PostgreSQL 17.6 and Azurite 3.38.0 in Docker, locked-mode restore): `net10.0` with ILCompiler 10.0.16 and `net11.0` with ILCompiler 11.0.1 both publish with no warnings, and `MessagingAot` passes all 7 checks and `ShopApi` all 16 on each, as does the trimmed (`PublishTrimmed`) variant of `MessagingAot` on each. The Linux `native-aot` jobs in CI (ubuntu-latest, PostgreSQL and Azurite containers) passed for both frameworks on commit `cd99461`.

On 2026-12-23 `samples/MessagingAot` gained a check that a contract marked `[Encrypted]` is still encrypted after trimming, since the attribute is read by reflection at registration, and one that a batch handler registered by the generated module receives a batch. Neither needs a service.

### Aspire sample

Traces were inspected on 2026-12-10: the AppHost ran with PostgreSQL and Azurite in Docker, an order was placed, and the dashboard's traces page showed `POST /orders` as one trace of 13 or more spans across `order-api`, `notifications` and `inventory` (the saga's and inventory's `process` spans with their PostgreSQL and queue spans below), and a separate `send` trace for each relay hop. Before a change to `ServiceDefaults`, the relay's and the receivers' polling (parentless PostgreSQL and queue client spans) made about 650 one-span traces a minute, enough to evict the order's trace within a minute; a sampler now drops parentless client spans, and an idle minute leaves the page empty. `AspireShop.Tests` gained a test that an order's `dispatch` and `process` spans share one trace id. The metrics and logs pages were not inspected. Ordering per key is not shown, by design: the sample uses Storage Queues, which refuses an ordered subscription at start, and the design page records that decision (D3).

Since 2026-12-10 the sample's projects reference the released packages from nuget.org (`1.0.0-rc.1.3`, `1.0.0-rc.2` from 2026-12-11, `1.0.0-rc.3` from 2026-12-13, `1.0.0` from 2026-12-14, `1.1.0-rc.1` from 2026-12-29 and `1.1.0-rc.2` since 2027-01-01), not the source projects (the sample's `Sinew.Generators` analyzer reference is gone too: the `Sinew` package carries the generator). `AspireShop.Tests` (Docker) passed on `rc.1.3` (9 tests) and on `1.1.0-rc.1` and `1.1.0-rc.2` (10 tests). On `rc.2`, `rc.3` and `1.0.0` a locked-mode restore passes and the test project builds with 0 warnings; the Docker tests were skipped on the machine that made the move (no Docker daemon) and run in CI. The test project still builds the `Sinew.Tool` project, because the tool is run as a process and cannot be a package reference.

The inventory service of `samples/AspireShop` replaced its three hand-written quarantine endpoints with `MapSinewQuarantine(policy, "/admin/quarantine")`. The list now answers active records by default (`?status=all` for every state) and uses a lower-case `status`; `AspireShop.Tests` (9 tests, PostgreSQL and Azurite in Docker, none skipped) passes. One of them runs the built `sinew` tool as a separate process against the running inventory service: it lists by reason, is refused with exit code 2 for a caller without the role, replays after the catalog is fixed (the order confirms), and exits non-zero on a second replay. The sample's development sign-in now also accepts its claims as a bearer token, because the tool sends only `Authorization: Bearer`.

## OpenAPI description of mapped routes

User page: [HTTP endpoints](../guide/http.md#openapi). No public API was added, and no shipped package gained a dependency.

### Built and tested

| Item | What exists |
|---|---|
| Visibility | `MapCommand` and `MapQuery` add the handler's `MethodInfo` to the endpoint. ASP.NET Core's API explorer skips an endpoint without one, and `MapMethods` adds none for a `RequestDelegate` |
| Request | `MessageBinder.Describe` lists what the binder reads, from the same serializer metadata and the same rule for query values, as `IParameterBindingMetadata`. It runs when the endpoint is built, so it sees group prefixes and `WithIdempotency`; the request path does not use it. The body is not `IAcceptsMetadata`, because routing would then answer 415 with no problem body |
| Responses | As before, plus 415 on a route that reads a body |
| Operation ID | `OperationIds`, an `IApiDescriptionProvider` that `AddSinewAspNetCore()` registers. The ID is not an endpoint name, because routing fails every request when two endpoints share a name, and one message may be mapped twice |
| Tests | `OpenApiDocumentTests` (21 cases) in `Sinew.AspNetCore.Tests` read the document that `Microsoft.AspNetCore.OpenApi` generates. `samples/ShopApi` checks its own document |

### Not built

- An `x-sinew` extension, summaries from the XML comments of a message, response headers, and security requirements from `[Access]`.
- A body schema without the properties that the route binds.
- A description of the quarantine endpoints.

### Verification status (2026-12-23, Windows, SDKs 10.0.116 and 11.0.101)

| Check | Status |
|---|---|
| `Sinew.AspNetCore.Tests`, Release | 224 passed on `net10.0` and on `net11.0`, with `Microsoft.AspNetCore.OpenApi` 10.0.16 and 11.0.0 |
| Native AOT | `samples/ShopApi` published for `net10.0` and `net11.0` (win-x64) with no warnings and passed its 17 checks on each |
| Not verified | The Linux `native-aot` job in CI with this change; Swashbuckle, NSwag and client generators |

## Outbox quarantine (ADR M18)

Decisions and options: [ADR M18](../adr/M18-outbox-quarantine.md), **proposed** on 2026-12-23 and not yet reviewed by the owner; implemented. User pages: [quarantine](../guide/durability/quarantine.md#outbox-rows), [outbox runbook](../guide/operations/outbox-runbook.md#a-parked-row).

### Built and tested

| Item | What exists |
|---|---|
| Option | `RelayOptions.UnreadableRows`: `Block` (default, as in 1.0.0) or `Quarantine`. The relay refuses to start when it is on and the store lacks `IOutboxQuarantineStore` |
| Relay | Parks each damaged row, renews the lease, sends the rest of the claim. Unknown formats, wire-profile failures and store failures block the shard. `RelayCycleResult.Parked`, events 106 and 107, `sinew.relay.rows.quarantined` |
| Stores | `IOutboxQuarantineStore` in the in-memory, PostgreSQL and EF Core stores, each call in one transaction. The existing `quarantine` table; no schema change |
| Release | `QuarantineService.ReplayAsync` puts the row back under its message ID: `Released`, `AlreadyInOutbox`, event 215. `MapSinewQuarantine` and `sinew quarantine replay` answer for both |
| Tests | `OutboxQuarantineStoreConformanceTests` (12 cases) on the in-memory store, PostgreSQL (ADO.NET and EF Core) and SQL Server (EF Core, with `NOCOUNT` off and on); `RelayQuarantineTests`; `OutboxQuarantineReleaseTests`; the runbook repair statements on PostgreSQL and SQL Server (`PostgreSqlOutboxRepairTests`, `SqlServerOutboxRepairTests`), each from a damaged row to a sent message; endpoint, tool and end-to-end cases |

### Not built

- A command that repairs an envelope; the runbook has SQL.
- Holding back the later messages of a parked row's key.

### Verification status (2026-12-23, Windows, SDKs 10.0.116 and 11.0.101)

In Release on `net10.0` and `net11.0`: `Sinew.Messaging.Tests` (1092), `Sinew.AspNetCore.Tests` (205) and `Sinew.Tool.Tests` (150) passed; `Sinew.Store.PostgreSql.Tests` passed 188 with 3 explicit tests not run; `Sinew.Store.EntityFrameworkCore.Tests` passed 427 with 4 skipped, because that store has no receipts. PostgreSQL was the container `postgres:17.6-alpine`; SQL Server was LocalDB (engine 17.0.4025.3).

The first of two full EF Core runs on `net10.0` had one failure: `SqlServerClaimTests.Every_plan_compiled_for_concurrent_claims_seeks_the_ready_index_without_a_sort` timed out while it read the plan cache of the shared LocalDB instance. It then passed three times alone and in the second full run.

**Not verified:** the SQL Server container image, a process or database killed during a move, a rolling upgrade with 1.0.0 hosts, Native AOT of the new code, a deployed service.

## Topology and environment check (ADR T1)

Decisions and options: [ADR T1](../adr/T1-topology-and-environment-check.md), proposed by the implementer on 2026-12-23, not reviewed; implemented. User page: [diagnostics](../guide/diagnostics.md).

### Built and tested

| Item | What exists |
|---|---|
| Library | `MessagingTopology` in `Sinew.Messaging`: contracts sent, subscriptions, and the send and receive rights of the relay, the application and each consumer, as canonical JSON (`topologyVersion` 1). `ITransportTopology` on the Service Bus, Storage Queues and RabbitMQ transports. Tests: `MessagingTopologyTests`, `TransportTopologyTests`, `RabbitMqTopologyTests` (configuration only, no broker) |
| `sinew topology` | Shows a file, or compares it with a baseline and exits 1 on any difference. `TopologyCommandTests` reads files that a real container wrote |
| `sinew environment check` | SDK 10.0.100 or later, the runtimes of a target under its roll-forward setting, one version of the Sinew packages. `EnvironmentCommandTests` uses a scripted `dotnet`, and `PackageMetadataTests` keeps the package list complete |
| Docs | Diagnostics guide, a compiled sample in `samples/DocSamples/Topology.cs` with a test |

### Not built

- An endpoint for the topology, role assignments, and any comparison with a broker. Recommendations are in the [roadmap](roadmap.md#decisions-not-commitments).
- Rights to create or inspect entities, and filtering by what one process of a split deployment runs.

### Verification status (2026-12-23, Windows, SDKs 10.0.116 and 11.0.101, Docker Desktop running)

Run in Release: `Sinew.Tool.Tests` (194), `Sinew.Messaging.Tests` (1055), `DocSamples.Tests` (91), and the Service Bus, Storage Queues, RabbitMQ and Azure Functions transport tests on .NET 10 and .NET 11; the 61 Service Bus emulator tests were skipped, because they are opt-in. `Sinew.Messaging`, the three transports and `Sinew.Tool` packed with package validation against 1.0.0. A console project that references the packed packages wrote a topology file, and the packed tool, installed in an empty folder, showed it, compared it, and checked that project's build output.

All 18 packages packed, and `Sinew.Repository.Tests` (411, .NET 10) passed on them. The Native AOT publish of `samples/MessagingAot` for `net10.0` had no warnings, and the executable passed its checks that need no service.

Not verified: Linux, a real broker, a RabbitMQ user or a Service Bus identity limited to the listed rights.

## Callers outside mapped routes and first start

User pages: [HTTP endpoints](../guide/http.md#controllers-and-hand-written-endpoints), [background jobs](../guide/security/access.md#background-jobs), [create the database and tables](../guide/stores/first-start.md).

### Built and tested

| Item | What exists |
|---|---|
| `UseSinewCaller()` (`Sinew.AspNetCore`) | A middleware that replaces the selected endpoint with one that sets the caller first. `HttpCaller.From(HttpContext, ...)` computes the caller for it and for the mapped routes. Tests: `SinewCallerTests` (18 cases): the same caller as a mapped route for five kinds of token, no caller for an anonymous request or a refused token, the action's request timeout as the deadline, a caller already set, a wrong place in the pipeline, and a mapped route that still computes its caller once |
| `CreateSystemScope(reason)` (`Sinew`) | Creates a scope with the system caller, from `IServiceScopeFactory` or `IServiceProvider`, and logs the reason to `Sinew.Audit`. Tests: `SystemScopeTests` (8 cases), and `OutboxShopSampleTests` for an event published outside a handler on PostgreSQL |

| First-start recipe, PostgreSQL store | `samples/OutboxShop` (`FirstStart.cs`, `ShopDatabase.cs`). `OutboxShopSampleTests` covers a missing database, a second start, four instances at once, the shop's own tables under a race, a role without DDL rights, and a service that starts before its tables exist |
| First-start recipe, EF Core store | `samples/EfCoreShop` (`ShopDb.cs`, `CreateShopTables.cs`), the same code for SQL Server and PostgreSQL. `EfCoreShopSampleTests` covers a missing database, a second start and four instances at once on each provider. `MigrationSampleTests` runs the migration that the EF Core guide shows, on SQL Server |

### Not built

- A caller for SignalR hub methods.
- A migration runner, and a check at host start that the tables exist.
- An audit record or sink. `Sinew.Audit` is a log category.

### Verification status (2026-12-23, Windows, SDKs 10.0.116 and 11.0.101)

| Check | Status |
|---|---|
| `Sinew.AspNetCore.Tests`, Release | 242 passed on `net10.0` and on `net11.0` |
| `Sinew.Tests`, Release | 184 passed on `net10.0` and on `net11.0` |
| `Sinew.Store.PostgreSql.Tests`, Release | 181 passed and 3 skipped (cost measurements) on `net10.0` and on `net11.0`, PostgreSQL 17.6 in Docker |
| `Sinew.Store.EntityFrameworkCore.Tests`, Release | 392 passed and 4 skipped (receipts, not implemented in this store) on `net10.0` and on `net11.0`, PostgreSQL 17.6 in Docker and SQL Server 2022 on LocalDB |
| Native AOT | `samples/ShopApi`, which now has a hand-written endpoint, published for `net10.0` and `net11.0` (win-x64) with no warnings and passed its 19 checks on each |
| Razor Page and SignalR hub | Run once by hand on `net10.0`, not part of the test suite: the page dispatched as the signed-in user and an anonymous request was denied; the hub method was denied with `no-caller-context` |
| Not verified | A real identity provider; Blazor; the Linux `native-aot` job in CI with this change; the first-start recipe on Azure SQL, a managed PostgreSQL or the SQL Server container; a restricted login on SQL Server |

## Claim check (ADR M19)

User page: [claim check](../guide/durability/claim-check.md). Decisions: [ADR M19](../adr/M19-claim-check.md), not reviewed by the product owner.

| Item | What exists |
|---|---|
| Core | `IClaimCheckStore`, `ClaimCheckOptions` (`Threshold`, `Exclude`), `SinewMessagingBuilder.UseClaimCheck` and `MaxPayloadBytes`, four `RejectReason` constants, the metric `sinew.claimcheck.payloads`. The relay and direct publish store, the consumer host and replay restore |
| `Sinew.ClaimCheck.AzureBlob` | `UseAzureBlobClaimCheck` with a URI and Entra ID, or a client factory. A check at the start that the container exists |
| Tests | `tests/Sinew.Messaging.Tests/ClaimCheck`, `ClaimCheckStoreConformanceTests` in the kit, `tests/Sinew.ClaimCheck.AzureBlob.Tests` on Azurite |

Not built: deletion of payloads, stores for other clouds, claim check for a `MessageConsumer` or `OutboxRelay` created by hand. Not verified: a real storage account, Entra ID, a lifecycle rule, throughput, memory use with many large payloads.

## Azure Event Hubs transport (ADR M20)

User page: [Azure Event Hubs](../guide/transports/azure-event-hubs.md). Decisions: [ADR M20](../adr/M20-azure-event-hubs-transport.md), not reviewed by the product owner.

| Item | What exists |
|---|---|
| `Sinew.Transport.AzureEventHubs` | `UseAzureEventHubs` with Entra ID and a checkpoint container, `UseAzureEventHubsEmulator`, checks of the entities at start, the metric `sinew.consumer.unreadable`, log events 600 to 607 |
| Tests | `tests/Sinew.Transport.AzureEventHubs.Tests`: 135 cases, on fakes and, with `SINEW_ACCEPT_EVENTHUBS_EMULATOR_EULA=Y`, 21 of them on the emulator 2.2.1. Without the variable those 21 are skipped, as in CI |

Fixed before the first release: a partition could pause for up to 60 seconds. That failed an emulator test in four of about 160 test runs. Two causes worked together:

- After a receive fails with an error that can be retried, `AmqpConsumer` of `Azure.Messaging.EventHubs` 5.12.2 waits for the rest of its receive time before it opens a new link, 60 seconds by default. The transport now sets 5 seconds. When a test cut the connections of the client, delivery went on after 57 seconds before the change and after 2 seconds with it.
- The transport opened a reader on partition 0 to find out whether the consumer group exists. When a second instance took that partition at the same moment, the emulator was slow to open the link of the new owner. This took 5 seconds in 37 of 187 takeovers. The reader is gone, and the start of the receiver reports a missing group. In 303 takeovers since then no partition paused. In two of them the SDK's own check made the start of the receiver return after 6 seconds, while events already arrived.

The wait is in the SDK, so it applies to the real service too. Whether the real service was slow after the check is not known.

Not verified: a real namespace, Entra ID and the roles, throttling, throughput.

## Azure Cosmos DB store (ADR M21)

User page: [Cosmos DB store](../guide/stores/cosmos-db.md). Decisions: [ADR M21](../adr/M21-cosmos-db-store.md), not reviewed by the product owner.

| Item | What exists |
|---|---|
| `Sinew.Store.CosmosDb` | `UseCosmosDb` with an endpoint and Entra ID, or a client factory; every store interface, optional ones included; `CosmosDbStoreTransaction.Enlist` for writes of the application; `CosmosDbSchema`; a check of the account and the container at start |
| Tests | `tests/Sinew.Store.CosmosDb.Tests`: the six store kits, lost answers, throttling and takeover by another process, on the emulator `vnext-EN20261123`. 184 cases |
| Conformance kit | `MaxRowsPerTransaction`, for stores that limit a transaction |

Not built: more than one logical partition, the change feed. Not verified: a real account, Entra ID, direct mode, consistency between replicas, request-unit cost, real throttling, the 2 MB limit of the service itself (the emulator does not enforce it), expiry of lock documents, throughput. The implementation was written before its tests ran; 93 of the 106 kit cases were then seen failing with the commit removed.

## Azure hosting packages (ADR M22)

User pages: [Azure Container Apps](../guide/cloud/azure-container-apps.md), [Azure Monitor](../guide/cloud/azure-monitor.md). Decisions: [ADR M22](../adr/M22-azure-hosting-packages.md), not reviewed by the product owner.

| Item | What exists |
|---|---|
| `Sinew.Hosting.AzureContainerApps` | `UseAzureContainerApps` (shutdown timeouts, relay name, readiness check), `MapSinewProbes`. Tests in `tests/Sinew.Hosting.AzureContainerApps.Tests` on a test server |
| `Sinew.Hosting.AzureMonitor` | `AddSinewAzureMonitor`. Tests in `tests/Sinew.Hosting.AzureMonitor.Tests` against a local stand-in for the ingestion endpoint |

Not built: scale rules or infrastructure code. Not verified: a container app, a real Application Insights resource, Entra ID, live metrics.

## OWASP Top 10 assessment

User page: [OWASP Top 10](../guide/security/owasp-top-10.md). Findings F20 to F31 of the [threat model](threat-model.md).

| Item | Status |
|---|---|
| Method | The code was read against each category of the 2025 list, and suspected defects were tried in tests on 2026-12-25 |
| F20 to F29 | Fixed, each with a test that failed before the fix |
| F30, F31 | Open and documented |
| Dependencies | No known vulnerability in the locked NuGet packages (OSV, 2026-12-25). A nightly job now also checks the packages of the documentation site |

This is a self-assessment by the implementer. Not done: a penetration test of a running service, an independent review, a cryptography review.
