# Stage status

What is built, what is not, and where the code differs from the design. Updated with every change that moves something between the lists. The roadmap is in the [implementation plan](../architecture/Sinew-Implementation-Plan.md).

Next work and priorities: [version 1.0 plan](v1-plan.md), [roadmap](roadmap.md). Competitor comparison: [feature parity](feature-parity.md).

## Delivery order

Decided by the product owner on 2026-12-06. Each step is finished and verified before the next starts.

| Order | Scope | Verified by |
|---|---|---|
| 1. Core | Local dispatch, policy and manifest, messaging core (envelope, in-memory transport, outbox and inbox, PostgreSQL store, lightweight sagas, scheduling), testing kit | Unit, property and Docker-based integration tests; allocation gates |
| 2. Azure stack | Azure Service Bus transport, Azure SQL (SQL Server) store, Cosmos DB store, Azure Functions and Container Apps hosting, Azure Monitor and OpenTelemetry export, Key Vault and Entra ID caller identity, Durable Task for long workflows | Local emulators and containers (Service Bus emulator, SQL Server, Cosmos DB emulator, Azurite) in CI; a real Azure subscription in the nightly workflow, which needs an account that does not exist yet |
| 3. Other clouds (planned) | Amazon SQS/SNS, DynamoDB, Lambda and ECS hosting, CloudWatch; Google Pub/Sub, Firestore and Spanner, Cloud Run, Cloud Monitoring; Kafka and RabbitMQ stay cloud-neutral and may come earlier | LocalStack and the Pub/Sub emulator in CI; real accounts nightly |

Nothing in rows 2 and 3 is built. Transports and stores are separate packages, so row 1 never depends on a cloud SDK, and the conformance kit is the gate every adapter must pass before it ships.

## Stage 1: local core (this repository state)

### Built and tested

| Area | What exists |
|---|---|
| Contracts (`Sinew.Abstractions`) | `ICommand`, `ICommand<T>`, `IQuery<T>`, `IEvent`, handlers, `IDispatcher`, `DispatchResult<T>`, `DispatchProblem`, `DispatchFailedException`, caller types, `[Access]`, `[PublishStrategy]`, `[HandlerLifetime]` |
| Dispatcher and pipeline (`Sinew`) | Admission, access guard, validation, resource authorizer, struct-based behaviors, before/after/finally hooks, events (sequential and parallel), telemetry |
| Source generator | Handler discovery, one generated route per message, module registration with the lifetime chosen by `[HandlerLifetime]`, generic handlers closed over the closed generic messages written in the project, `[Use]` and `[assembly: ApplyBehavior]`, diagnostics `SNW0001` to `SNW0009`, `SNW0011`, `SNW0012` |
| `Sinew.Testing` | `TestHost`, `FakeDispatcher`, `TestCaller`, `MessageLog` |
| Samples | `samples/GettingStarted` and `samples/GenericHandlers`, published with Native AOT |
| Benchmarks | `benchmarks/Sinew.Benchmarks`, with MediatR 12.5.0 listed for comparison |
| Repository | CI, CodeQL, dependency review, release workflow (never run), docs site build |

### Not built in stage 1

- `StreamAsync` and stream behaviors.
- Analyzers `SNW0101`, `SNW0102`, `SNW0201` and the code fixes. Only the eleven generator diagnostics above exist.
- MediatR compatibility shims (`IRequest<T>`, `ISender`, `IPipelineBehavior<,>`).
- The validation adapter over `Microsoft.Extensions.Validation`. Validation uses Sinew's own `IValidator<T>`.
- A generated `AddSinew()` that registers the modules of every referenced project. Each module is registered by calling its own `Add{Name}Module()`.
- An entry adapter that creates user callers (`Sinew.AspNetCore`). Outside tests, applications can only use `CallerContext.System(reason)`.
- Comparison benchmarks against Mediator and DispatchR, and the interceptor spike (S1).
- Compile-checking every code sample on the getting-started and handler pages in CI.
- Three features that are designed, documented as planned, and not built. Each is a named work item, not part of an unnamed later stage:
  - **Message-body encryption** for compliance regimes (PCI-DSS, HIPAA, GDPR) that require encryption at rest above what the broker provides: envelope-level encryption with a key-provider abstraction (guide: `guide/security/encryption.md`). Depends on the envelope and codecs from stage 3.
  - **Partitioned sequential messaging**: per-key ordering with parallelism across partitions (guide: `guide/messaging/partitioning.md`). Depends on the consumer host from stage 3.
  - **Batch message processing**: `IBatchHandler<T>`, `[Batch]`, `[Dedupe]` (guide: `guide/handlers/batching.md`). Depends on the consumer host from stage 3.
- Everything else in stages 2 to 5: outbox, inbox, idempotency, sagas, transports, stores, scheduling, multi-tenancy, HTTP.

### Where code and design differ

The decisions taken while building are listed in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md) under "Implementation, stage 1". The ones readers are most likely to trip over:

- The getting-started page says you write no registration code. In stage 1 you call `AddSinew()` and one `Add{Name}Module()` per project.
- The pages describe a package set (`Sinew.AspNetCore`, `Sinew.Messaging`, stores, transports) that does not exist yet.
- Outbox order is commit order (roadmap 0.6, [ADR M2](../adr/M2-outbox-ordering.md)). The PostgreSQL store draws the outbox `sequence` at commit under a lock, so staging transactions commit one at a time; the design pages that show an identity column describe the earlier layout. The in-memory store always did this. Verified on PostgreSQL 17.6 in Docker, not on a standby, not at production scale.

### Known limitations

Found by independent reviews of this stage and not fixed. Each is a gap a user can hit; none is hidden by a test. The items that were fixed after the second review are listed in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md).

- **Events from other assemblies.** A handler for a base type or interface declared in another assembly is attached to the public, non-generic, concrete events declared in assemblies that reference `Sinew.Abstractions`. Events in assemblies that do not reference it cannot be events, so none are missed. The generator walks those assemblies on every compilation, which costs time in a solution with very large contract assemblies; this has not been measured. Internal events of another assembly are not reachable, by design.
- **Concurrent dispatches in one scope share one nesting counter.** Kept on purpose: tracking depth per async flow needs an `AsyncLocal`, which costs an allocation per dispatch and would give back the gain in [Performance](#performance). Many `SendAsync` calls started at once in a single scope count towards `MaxNestingDepth` together, so a limit lower than the fan-out rejects some of them with `max-nesting-depth`. Parallel event handlers are not affected: they carry the depth into their child scope.
- **Result types after hooks.** Result types are compared by symbol, ignoring nullable annotations and tuple element names, but an after hook (`IAfterHandler<,>`) must still be declared on the same result type as its handler.
- **Generator edge cases.** A behavior's `unmanaged`, `notnull` and `allows ref struct` constraints are not checked (`new()`, `class` and `struct` are); a derived record of a handled message reports `SNW0001`; the module name defaults to the last assembly segment, so `A.Core` and `B.Core` collide unless one sets `<SinewModuleName>` (the property reaches the generator through the package's `buildTransitive` props; checked in a generator test, in the package contents, and in a throwaway project that referenced the packed package).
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
| Tests on `net10.0` | Pass (165 tests across three projects) |
| Tests on `net11.0` | Pass (the same 165 tests), locally on SDK 11.0.100 and in CI on Linux and Windows. Not supported yet: no benchmark or Native AOT run on .NET 11, and the support decision is deferred |
| Native AOT publish and run | Passes on win-x64 with the sample, and the Linux job in CI passed on `develop` |
| Coverage | At least 90% of lines and 85% of branches in each source assembly (see the [test plan](test-plan-stage-1.md)) |
| Package validation (`dotnet pack`) | Passed for the three packages after the second round of fixes |
| Release workflow | Written, never run. It needs a `nuget` environment with a required reviewer and a `NUGET_API_KEY` secret |

## Dispatcher to outbox (roadmap 0.1)

`PublishAsync` of an integration event stages it in the outbox. Decisions and options: [ADR M1](../adr/M1-dispatcher-to-outbox.md). Guide: [publishing integration events](../guide/messaging/publishing-integration-events.md).

### Built and tested

| Area | What exists |
|---|---|
| Contracts (`Sinew.Abstractions`) | `IIntegrationEvent`, `[Message(name, Version = n)]` |
| Dispatcher (`Sinew`) | `PublishAsync` of an `IIntegrationEvent` never runs local handlers; it hands the event to an internal publisher seam, denies a scope with no caller, honours a cancelled token, and throws `InvalidOperationException` when messaging is not configured |
| Registration (`Sinew.Messaging`) | `AddSinewMessaging(m => ...)`, `SinewMessagingBuilder` (`UseInMemoryStore`, `AddContract<T>`, `Shards`, `ServiceName`, `ConfigureRelay`), `StoreTransactionAccessor` (`Current`, `Use`) |
| Store and transport registration | `UsePostgreSql(NpgsqlDataSource)` and `UsePostgreSql(Func<IServiceProvider, NpgsqlDataSource>)`; `UseInMemoryTransport()` |
| Sample | `samples/OutboxShop`: PlaceOrder writes the order and publishes OrderPlaced in one PostgreSQL transaction; the relay sends; an inventory consumer reserves stock once. Run by `OutboxShopSampleTests` |
| Metric | `sinew.outbox.publish`, tag `sinew.staging` (`transaction`, `own-transaction`) |

### Not built (rest of 0.1 and neighbours)

- Contract registration emitted by the source generator, and `[OrderingKey]` on a property. Contracts are registered with `AddContract<T>`, one call each.
- Handlers declared with `IEventHandler<T>` for an integration event are not called by `PublishAsync`, and nothing delivers to them yet. The consumer host (0.2) will; until then use `MessageConsumer.Handle<T>`.
- A hosted service that runs the relay and consumers (0.2). Nothing starts `OutboxRelay.RunAsync`.
- `[Transactional]` unit of work: the application calls `StoreTransactionAccessor.Use` itself. The EF Core store (3.3) is not started; ADR M1 records how it will join.
- Analyzer SNW0202 (publish outside a transaction). The `own-transaction` counter is the only signal.
- Inheriting the transaction in child scopes (parallel event handlers), correlation and causation on `PublishAsync`, `PublishToTopicAsync`, `PublishOptions`, best-effort delivery, remote commands through `SendAsync`, routing by pattern.
- Any transport other than in-process. No real broker was exercised.
- The ordering defect (0.6) is unchanged: two transactions that stage one key at once can commit out of sequence order.
- `samples/OutboxShop` is not published with Native AOT and no AOT run was made of the messaging packages.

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
| Not verified | Native AOT of the messaging packages and the sample; any broker; behaviour under concurrent publishers (ordering, 0.6); EF Core |

## Scheduling and idempotency (roadmap 0.4 and 0.5)

Decisions and options: [ADR M5](../adr/M5-scheduling-and-idempotency.md). Guides: [scheduling](../guide/messaging/scheduling.md), [idempotency receipts](../guide/durability/idempotency-receipts.md). Built on branch `wt/idempotency`; not merged.

### Built and tested

| Area | What exists |
|---|---|
| Scheduling (`Sinew.Messaging`) | `IMessageScheduler` (`ScheduleAsync` at a time or after a delay, `CancelScheduledAsync`), `ScheduledMessageId` (text), staged through the outbox transaction path; clock is `TimeProvider` |
| Recurring | `RecurringSchedule.Every` and `.Cron` (5 or 6 fields, UTC, in-house parser), `builder.Recurring(name, schedule, message, missed)`, `ConfigureRecurring`, `RecurringScheduler` (`SyncAsync`, `TickAsync`, `RunAsync`, `OccurrenceId`), `Missed.RunOnce` and `Missed.Skip` |
| Idempotency (`Sinew.Messaging`) | `IdempotentExecutor` (low-level bytes form and typed JSON form, `PurgeExpiredAsync`), `IdempotencyOptions`, `ConfigureIdempotency`, `IdempotencyStatus` |
| HTTP (`Sinew.AspNetCore`) | `.WithIdempotency(requireKey, window)` on `MapCommand`: `Idempotency-Key`, stored 200 and 204 responses, `Idempotent-Replayed`, 409 on a different request or an in-flight timeout, 400 on a missing or malformed key |
| Store SPI | Optional `IReceiptTransaction` and `IRecurringTransaction` on the store transaction; implemented by the in-memory and PostgreSQL stores. PostgreSQL gained the `receipt` and `recurring` tables (schema version unchanged) |
| Conformance kit | Three cases added to `StoreConformanceTests` (cancel under an open transaction), and opt-in `ReceiptStoreConformanceTests` (10 cases) and `RecurringStoreConformanceTests` (8). Both stores pass |
| Samples | `samples/OutboxShop`: `PlaceOrderOnce` (receipt, order, event and reminder in one transaction), reminders, a recurring report; `samples/DocSamples/HttpIdempotency.cs` (compiled only) |
| Metrics | `sinew.schedule.scheduled`, `sinew.schedule.cancelled`, `sinew.recurring.runs`, `sinew.idempotency.requests` |

### Not built

- A hosted service that runs `RecurringScheduler.RunAsync` and `PurgeExpiredAsync` (0.2). Nothing starts them.
- Recurring overlap policy, pause, resume, trigger, time zones, orphan marking, the operator CLI.
- A cancellation tombstone and native broker scheduling. Cancel after the relay claimed the row returns `false` and the message is sent.
- Message expiry (`[Expires]`), `PublishOptions.DeliverAt`.
- `[Idempotent]`, the `[Transactional]` unit of work, `Sinew:Idempotency:*` configuration, OpenAPI metadata for `Idempotency-Key`, time-partitioned receipt drop.
- Re-checking access on a replay: a caller who lost access can replay its own stored success inside the window.
- On an HTTP route the executor owns the transaction, so a handler's writes to its own database are not atomic with the receipt (the sample shows the joined form that is).
- The EF Core store does not implement the two capability interfaces yet.
- Message IDs are still GUIDs in the store; schedule IDs convert at the boundary.

### Where code differs from the design

The design pages describe `dispatcher.ScheduleAsync`, a lease per recurring schedule, `[Idempotent]` on the message, and a receipt returned only after the access check. The code uses `IMessageScheduler`, a version compare-and-set, `.WithIdempotency()` on the route, and checks access inside the dispatch only. The pages carry a note where they differ. The full list is in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md).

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
| Not verified | Native AOT and trimming (`Sinew.AspNetCore` now references `Sinew.Messaging`; `samples/ShopApi` was not republished); any broker; the cost of a keyed request (no benchmark); the EF Core store; clock skew between instances |

### Repository caveat

The repository uses the SHA-256 object format (64-character commit IDs). Pushes to `github.com` work, and `actions/checkout` reads it: CI, CodeQL and Docs ran on `develop` and CI (Linux and Windows build and test, Native AOT publish, pack) passed. The first CI run found a test that only fails in CI: snapshot files were located through `[CallerFilePath]`, which deterministic CI builds rewrite; fixed. The release workflow has never run. SourceLink stays switched off because its GitHub task accepts only 40-character IDs. If that matters, recreate the repository with the default SHA-1 format and move the commits across.
