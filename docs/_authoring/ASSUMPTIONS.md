# API and behaviour additions made while writing the docs

Writers added these beyond the architecture document. Review before treating them as decided.

## Writer B (configuration, messages, handlers)
- Config sections `Serialization`, `Consumers`, `Startup`; `SinewConfigurationException`; route `.Codec()`, `o.Codecs.Add*()`; MSBuild `<SinewManifestBaseline>`.
- `IUpcaster<TFrom,TTo>`; fault messages named `<name>.fault` for `Fault<T>`.
- `[assembly: SinewModule]`; `IPureCommandHandler<,>`, `Handled.Empty`; `DispatchException`; `HandlerTimeoutException`.
- `[Order(n)]` for hooks and sequential event handlers; `o.Events.DefaultPublishStrategy`, `UsePublisher<T>()`, `[PublishStrategy(Publisher = ...)]`; `EventHandlerExecutor.InvokeInNewScopeAsync`.
- `ValidationResult.Valid` / `Invalid(...)`.
- `o.Errors.ForAll()`, `.On<T>(predicate)`, `Backoff.Fixed/Linear/WithMaxDelay`, `IErrorAction`, `ErrorDecision`.
- Test host: `host.PublishAsync`, `StreamAsync`, `TrySendAsync`, `Services`.
- Behaviours: default durable error policy `ThenSchedule(5, exponential 1 s, jitter)` then `Quarantine`; parallel publish uses a child scope per handler outside the unit of work; failed batches are bisected to isolate the poison message; `MapStream` takes a POST body and writes an `event: error` frame on failure after the first item; `[Retry(n)]` = scheduled retry on message routes, inline retry on local routes.

Conflicts fixed in the architecture doc: `order:` named argument; `Requeue()` added to error actions; provider names case-insensitive (`RabbitMq`); `TransportCapabilities` and `ITransport` aligned with API.md; `CircuitBreaker` clarified as a listener setting.

## Writer A (introduction, migration)
- `o.UseMediatRCompatibility(cfg => ...)` (keeps MediatR behavior registration order); `o.Events.DefaultPublishStrategy` (writer B used `o.Events.DefaultPublishStrategy`: unify in review).
- Parallel publish throws an `AggregateException` of every failure, also when only one handler fails; sequential publish throws the original exception.
- A failing local `IEvent` handler rolls back the unit of work; isolation applies only to outbox-fed handlers.
- `IDispatcher` scoped; handlers transient from the caller's scope; lower `order:` runs outermost.
- `modelBuilder.AddSinewTables()`, `TestHost.Services`, Aspire `.WithSinew()`.
- `MapQuery` maps a `null` result to 404.
- Interop: `t.Envelope(EnvelopeFormat.MassTransit|NServiceBus, map => map.Map<T>(...))`; `Sinew.Interop.Wolverine` with `t.UseWolverineBridge()`.

Conflicts fixed: pure handlers use `IPureCommandHandler<,>`; MapCommand returns 200 with the result (204 no result, 202 remote command); compat behavior ordering clarified; closed message hierarchies defined for .NET 10.

## Writer C (messaging, sagas, workflows)
- `DispatchException` (`Failure`, `Problem`); route `.Destination(name)`; route patterns (`*` one segment, `#` many, most specific wins).
- `o.Ordering.MaxActiveKeys`, `MaxWaitingMessages`, `Overflow` (`OrderingOverflow.Pause|Park`), `DrainTimeout`.
- `o.Scheduling.NativeHandoffWindow`; recurring `Overlap.Allow`, `Missed.Skip`; six-field UTC cron; CLI `schedule pause|resume|trigger`.
- `[LocalQueue(Capacity)]`, durable by default; `[Saga(Retention)]` default 7 days.
- `o.Workflows.UseTemporal|UseDurableTask|UseDaprWorkflow`, `Start<,>`, `Signal<,>`; test host `host.Workflows`.
- SNS/Pub/Sub attributes `topic`, `topic_<placeholder>`.
- Behaviours: best-effort messages held until commit; broadcasts staged through the outbox; an integration event never reaches its own service's handlers inline; `Complete` on a tombstone is a no-op; expired `RequestAsync` requests are dropped, not quarantined.

Conflicts fixed: checkout saga guards (timeout after Confirmed, late StockReserved, release overtaking reservation) moved into the architecture doc; cart reminder cancel is atomic only with a shared store; `[Access]` default now includes `Workload`; saga concurrency claim limited to one listener; `NotFound(TMessage, SagaNotFoundContext)` can emit compensations; broadcast analyzer is SNW0003.

## Writer E (transports, cloud)
- Config: `Sinew:ServiceName`; transport keys `AutoProvision`, `MaxMessageBytes`, `ScheduleHandOffWindow` (5 min), `MaxLeaseRenewal` (30 min); provider keys (Kafka `ConsumerMode`, `Sasl.TokenProvider`; SQS `Region`, `ServiceUrl`, `QueueType`; Pub/Sub `ProjectId`, `EmulatorHost`, `Scheduling: CloudTasks`; Service Bus `Tier`, `Sessions`); sections `ClaimCheck`, `Encryption`.
- `UseAmazonSqs(Action)`, `UseGooglePubSub(Action)`, `UseDapr(component)`, `UseDurableLocal()`, Aspire `WithSinewTopology()`, `TransportConformanceTests<TFixture>`; ActivitySource/Meter name `Sinew`.
- Default physical names: events `<family>`, commands `<family>-commands`, one subscription per service, shards `-NN`.
- Behaviours: broker DLQ messages are read back into quarantine; Event Hubs checkpoints in the service database; database queues order per key.

Conflicts fixed: adapter lists in sections 4, 7.5 and 15.6 include SQS/SNS, Pub/Sub and database queues, MQTT marked deferred, native count corrected to 10; SNS and Pub/Sub rows added to the 7.9 topic table; MSK has no share-group DLQ; `payments` queue uses `.Destination`; `bicep`, `hcl`, `text` fences allowed. (TransportCapabilities, `RabbitMq` and `Requeue` were already fixed.)

## Writer F (HTTP, security, AI, hyperscale, testing, operations, reference)
- HTTP: `.Created(location)`, `.Accepted()` (writer used `.Ok()`; changed), optional `method:`, `Idempotent-Replayed` response header.
- Security and AI: `AuthorizationOutcome.Allow|Deny|NotFound`, `ICallerContextAccessor`, `IAuditSink`, `[Audited]`, `o.Encryption`, `IKeyProvider`, `o.AI`, `[TokenBudget]`, `UseModelRateLimit()`, `UseTokenBudget()`, `AddTokenExchange()`.
- Scale: `o.Admission`, `Burst`, `o.Cells` with `ICellRouter`, `.Shared()`.
- Hosting and tooling: `IServerlessConsumer`, `IOutboxSweeper`, `o.Module`, `MapSinewAdmin`; CLI `--fail-on`, `--format`, `--current`.
- Testing: `host.Saga<T>`, `host.Logs`, `host.Keys`, `host.Admission`, `TestHost.StartAsync(services, configure)`.
- Packages: `Sinew.Azure|Aws|GoogleCloud` (unified to `Sinew.Cloud.*`), `Sinew.Testing.Conformance`; analyzer SNW0203.
- Metrics naming scheme in reference/metrics.md is canonical (`sinew.admission.rejected`, `sinew.cdc.lag`, `sinew.ordering.parked_keys`).
- `[PersonalData]` shares its simple name with ASP.NET Core Identity's attribute; the encryption page documents the alias workaround. Consider renaming before 1.0.

Conflicts fixed: commands default to 200 with the result (204 no result, 202 remote; `.Accepted()` opt-in), overriding the writer's 202 default; SNW0101 scoped to HTTP, gRPC and MCP with implicit Workload access for transport routes; section 14 lists Pub/Sub, durable-local, the conformance kit and all CLI commands. SNW0204 is in 6.8 and TransportCapabilities was already aligned. Pending: align design-page metric names with reference/metrics.md.

## Writer D (durability, stores, multi-tenancy)
- Config: `o.Relay(...)` (`LeaseDuration`, `SweepInterval`, `Shards`, `MaxBackoff`, `Cdc:PollDelay|SlotName|PublicationName|CaptureInstance`); store `Schema`, `Migrations`; `UnitOfWork:TransactionalCommandsByDefault`; `Idempotency:ConcurrentWait|RequireKey`; `Dedupe:RetentionCheck`; `Quarantine:*`; `o.ClaimCheck(...)`; `Tenancy:*`, `t.Fairness(...)`.
- Store units of work: `IPostgreSqlUnitOfWork`, `ISqlServerUnitOfWork`, `ICosmosUnitOfWork.BatchFor(PartitionKey)`, `IDynamoDbUnitOfWork.Add(TransactWriteItem)`; EF `Enlist<T>()`, `PerTenant(...)`, `modelBuilder.AddSinewTables()` (unified); `StoreTransactionLimitException`, `MessageTooLargeException`.
- Operations: `IQuarantineOperations`, `MapQuarantineEndpoints`, `QuarantineReason`, four `Sinew.Quarantine.*` policies; `IConsumerOperations.ReplayAsync(ReplayOptions)`.
- Tenancy: `TenantDescriptor`, `TenantStatus`, `TenantSource.Custom<T>`; CLI `--tenant`, `--all-tenants`, `--endpoint`, `--rate`, `--dry-run`; `TenantIsolationTests<T>`.
- Design decisions: a `scheduled` table; SQL Server outbox clustered on a `bigint` sequence (SQL Server does not sort UUIDv7 by time); Cosmos DB and DynamoDB stores are CDC-only; database-per-tenant routes use the inbox, not offset checkpoints.

Conflicts fixed: MongoDB and SQLite marked deferred in 7.6, section 14 and Appendix A. TransportCapabilities, CLI list and `Requeue` were already fixed. Pending: align store table names with design/message-store-schema.

## Writer H (design runtime)
- SPI: `SendBatchException`, `SettlementDecision.Deferred`, `IPartitionAwareSink`, descriptor and enum types.
- `ISagaStore`/`SagaRecord`, `[Saga(Supersedes)]`, `ITenantCatalog` shape, `IAuditSink`, `ScheduledMessageId` carries a store ID, `Missed.RunAll`, package `Sinew.Conformance` (unified to `Sinew.Testing.Conformance`).
- Relay: a new owner takes over rows claimed under an older fencing token; senders keep per-key order within a batch; unkeyed rows are sent right after commit by the writing instance; resharding pauses briefly so keys never reorder.
- Consumer host: striped offset checkpoints with merge-only updates; failed batches split in half to isolate the poison message.
- Retry rows are polled by the partition owner, not sent through the broker; tenants spread across databases use inbox dedupe; tenant moves wait out the catalog cache lifetime before copying.
- 429 for rate limits; specific admission thresholds; config defaults and `sinew.*` metric names (reconcile with reference/metrics).
- Numbers added: Pub/Sub 10 MB, Event Hubs 1 MB, PostgreSQL slot defaults of 10, DynamoDB Streams 24 h, KMS 7 to 30 day deletion window.

Conflicts fixed: CheckoutSaga declares `StartedBy`; saga NotFound retries for `Sagas:NotFoundRetryWindow` (2 min) before quarantine, now in the architecture doc and saga guide. TransportCapabilities was already aligned. Pending: store column names against design/message-store-schema.

## Writer G (design core)
- `Next<TMessage, TResult>` is a struct; behaviors call `next.InvokeAsync(message, ct)` (guide samples updated). Stream behaviors keep a `Func` delegate.
- `SendAsync<TResult>` routes through a slot keyed by result type; the generator emits its own System.Text.Json metadata and request delegates (generators cannot see each other's output); a user-written context is the escape hatch.
- Analyzer IDs SNW0010 to SNW0015, SNW9000, SNW91xx for deprecations.
- Idempotency receipts partitioned by expiry day, so a per-key database lock (not a unique index) enforces one execution; inbox as a fixed ring of daily slots keyed from the UUIDv7 timestamp; PostgreSQL sequence `CACHE 1`; SQL Server IDs as `binary(16)`.
- Envelope: 10-attribute budget for SQS, compact binary layout, XxHash128 payload hash; `originsub` extension; `DispatchFailedException`, `IAuditSink`.
- Parallel publish runs as Sequential inside a unit of work.
- Limits added: Cosmos DB 2 MB items, DynamoDB 400 KB items and 24 h stream retention, RabbitMQ 16 MiB default message size, Pub/Sub attribute limits.

Conflicts fixed: guide `next(...)` calls changed to `next.InvokeAsync(...)`; `netstandard2.0` target holds message interfaces and attributes only; removing an optional property is Review (manifest) and not a new version (messages guide); trace context removed from encryption associated data. SNS 256 KiB default, configurable to 1 MiB, was checked in the earlier fact-check pass.

## Implementation, stage 1 (decisions taken while building; review against the design)
- Routes are found by the runtime type of the message in a `FrozenDictionary<Type, Route>`, not by a slot keyed by result type. Events are routed the same way; a handler for an interface or base type is attached to every concrete event that implements it.
- Added public contracts not in the API sheet: `IAccessPolicyEvaluator`, `AccessDecision`, `IResourceAuthorizer<T>`, `AuthorizationOutcome`, `IValidator<T>`, `ValidationResult`, `ICallerContextAccessor`, `SinewOptions` (`MaxNestingDepth` 16, `DefaultPublishStrategy`), and `TrySendAsync` overloads for commands without a result and for queries.
- Module registration is explicit: each project gets a generated `Add{Assembly last segment}Module()`. The generated `AddSinew()` that calls the modules of every referenced project is not built; the getting-started page describes it as if it were.
- Only `CallerContext.System(reason)` is public. Non-system callers are created by entry adapters through `InternalsVisibleTo`; stage 1 has no adapter, so applications cannot yet create a user caller outside tests (`Sinew.Testing.TestCaller`).
- Sequential event strategy runs handlers in fully-qualified-name order and stops at the first failure. Parallel runs each handler in a child scope with the caller copied and throws an `AggregateException` of all failures.
- A failing finally hook is logged and does not change the result. Finally hooks receive the exception of the handler or of a failing before hook.
- A handler exception becomes the `unhandled-exception` error only in `TrySendAsync`. `SendAsync` lets it propagate, and cancellation is never mapped.
- Metric `sinew.dispatch.duration` and the dispatch activity carry the tags `sinew.route` and `sinew.outcome`; the activity source is `Sinew`. The meter comes from `IMeterFactory` when registered. A caller that cancels is tagged `cancelled`, and a dispatch with no route is recorded under the message type with outcome `not_found`.
- Source link is switched off because the repository uses the SHA-256 object format, which the SourceLink GitHub task does not accept.
- An independent review changed these behaviours: an evaluator's `Reason` is never returned to callers (the code is always `policy-denied`); `AuthorizationOutcome.Deny` is the zero value so an uninitialised outcome denies; an undefined `CallerKind` is denied; `ICallerContextAccessor.Set` treats claims and deadline as part of the identity; a token that is already cancelled stops a dispatch before any work.
- Validators, resource authorizers and hooks written for a base type or interface (including a plain `IMessage` interface) apply to every message that has it, the same rule events use. A type that implements a Sinew contract but is private, protected or generic is reported as `SNW0003` instead of being skipped.
- Each module generates its own route for an event, so one event may have several routes. The dispatcher runs them one after another in registration order and stops at the first failure.
- Generated type and file names escape `_` as `__` and `.` as `_`, so names that differ only in separators stay distinct.
- The Native AOT samples once overrode the SDK-bundled ILCompiler (10.0.9, CVE-2026-111497) with 10.0.15. The override was removed when CI moved to the pinned SDKs 10.0.405 and 11.0.101, which bundle a patched version; keeping it pinned the AOT compiler below the runtime and broke Linux publish.
- A second review round changed these behaviours:
  - Publishing an event requires a caller even when no handler exists, so a missing caller shows up in development rather than only once a handler is added.
  - `[Access]` on an event type applies to its route; before, it was ignored and any caller kind could publish.
  - Finally hooks receive `CancellationToken.None`, because cleanup that runs with an already-cancelled token cannot do its work.
  - `HookResult.Stop(null)` is accepted on a command that returns nothing.
  - A handler, validator, authorizer or hook that implements its contract only explicitly is called through the interface instead of producing code that does not compile.
  - An invalid assembly-wide `[ApplyBehavior]` reports `SNW0011` once, at the attribute.
  - An assembly-wide `[ApplyBehavior]` with a `Namespace` that leaves it only events reports `SNW0017`, a warning (2026-12-23). Messages count when this project declares or handles them, so a referenced event nobody handles here does not trigger it. A namespace that matches nothing is not reported: a shared conventions file may name one that a project does not have.
- A third round changed these behaviours:
  - A behavior that implements `IBehavior<,>` explicitly is called through the interface, as handlers and hooks already were.
  - A handler or after hook whose result type differs from its message only in nullable annotations or tuple element names matches the message. The generated route then disables warning CS8619, so the difference never surfaces as a warning in code the user cannot edit.
  - A handler for an abstract class or interface message reports `SNW0004` and gets no route, because routes are found by the runtime type. `SNW0004` is not in the design's analyzer catalog; the code uses its own numbering for `SNW0001`-`SNW0004`.
  - The MSBuild property `SinewModuleName` replaces the assembly-derived module name (`Add{Name}Module()`), taken whole instead of the last segment, so assemblies that end alike can coexist. It is passed through `buildTransitive/Sinew.props` in the `Sinew` package.
  - `[Use]` of a behavior with a `new()` constraint reports `SNW0012` for a message (or result) without a public parameterless constructor, or with `required` members; an assembly-wide behavior is skipped for it. A nullable annotation that breaks a constraint does not remove a behavior: the compiler only warns, and dropping an audit or cache behavior without a word would be worse.
  - A handler for a base type or interface from another assembly gets a route in this module for each public concrete event of referenced Sinew assemblies that implements it, so an event can have routes in several modules.
  - `FakeDispatcher.Strict()` makes an unconfigured command or query with a result throw; commands without a result are not affected.

## Implementation, stage 2 (decisions taken while building; review against the design)

- Manifest scope: only the route subset exists (ID, kind, access, callers, policy, validation, resource authorizer, pipeline). Bindings, contracts and schemas, topics, system elevations, startup enforcement, SNW0103/SNW0104 and a published JSON Schema are not built. `sinew manifest check` replaces the design's `diff`; it has no `--format` and no markdown output.
- Pipeline stage names come from `PipelineStages` in the generator, not from the design's example: `Telemetry`, `Admission`, `Access`, then optional `Validator:<type>`, `ResourceAuthorizer:<type>`, `Behavior:<type>`, `Before:<type>`, then `Handler:<type>`, then optional `After:<type>` and `Finally:<type>`. The generic part of a type name is stripped. The guide's earlier sample (`RateLimit`, `UnitOfWork`, order numbers) describes stages that do not exist yet.
- `--fail-on` defaults to `any`, not the design's `widening,breaking`: there are no schemas to break, and any difference, a `Changed` one included, leaves the committed file stale. The default was `widening,narrowing` until a review found that a new internal route or a removed validator then passed and the file drifted.
- The tool reads a target's routes and those of every assembly it references, transitively, in the target's output folder. Each project's generator records only its own routes, so a host given alone used to miss its module projects. Following references (not scanning the folder) mirrors what the host registers through `Add{Name}Module()` and ignores stale `.dll` files left by earlier builds. A module loaded without a compile-time reference is not found and has to be listed as a target.
- ADR, how the tool reads routes. Options: (a) load the assembly and reflect; (b) call a manifest provider in the host; (c) read generator-emitted assembly attributes with `System.Reflection.Metadata`. Chosen (c). It never executes user code or needs the host's configuration, secrets or database, it is deterministic across machines, and it works on a trimmed or AOT-published project's build output. Cost: the data must be expressible as attribute arguments (strings, enums, bools), so richer manifest content will need a second encoding (an embedded resource) or the tool will have to grow a second reader. The attribute is `EditorBrowsable(Never)` and `[assembly: SinewRoute]` is not a supported user API. Event routes added by hand (not generated) are invisible to the tool; the runtime `IRouteManifest` includes them, and a test asserts both agree for generated routes.
- `Sinew.Tool` targets `net10.0` with `RollForward=Major`, so it runs on .NET 11 without a second install. It has `InternalsVisibleTo` access to `Sinew` for the manifest reader/writer and to `Sinew.Messaging` for the topology reader, so each JSON format has one implementation.
- Manifest JSON is canonical: `
` newlines, two-space indent, relaxed escaping, routes sorted ordinally by ID, callers in enum order. `manifestVersion` 1; the reader rejects other versions and unknown access or kind names with `FormatException`.
- msbuild `-getProperty:TargetPath` prints the bare value for one property, not JSON; the resolver takes the last non-empty line. The first version of its tests assumed JSON and was corrected after a run against the packed tool.
- Validation is a separate opt-in package (`Sinew.Validation`), not built into `Sinew`, so the stable core does not reference an experimental API and a consumer who writes validators by hand pays nothing. This contradicts the guide claim that attributes are validated with no registration; the guide now says so. Validators are hand-declared per message (`class X(AttributeValidationEngine e) : AttributeValidator<M>(e)`), because the generator discovers validators by type and cannot create one for an attribute-only message without a design change. That change (auto-generating the validator) is not made.
- The design said the Sinew generator emits `[ValidatableType]` metadata for every message. It does not: `Microsoft.Extensions.Validation` ships its own generator that intercepts the user's `AddValidation()` call and covers `[ValidatableType]` types only, so the user must call `AddValidation()` and mark each message. Sinew cannot make either on the user's behalf.
- ASP0029 trade-off: on .NET 10, `[ValidatableType]` and the resolver API raise ASP0029. A pragma covers the one adapter file; the package's `buildTransitive` props set `NoWarn=ASP0029` in consumers, because their messages would not compile warning-free otherwise. Cost: it hides ASP0029 for every other experimental call in those projects. Alternative not taken: ask users to suppress it themselves.
- .NET 10 and .NET 11 differ in the Validation API: 10.0.15 uses `ValidateContext.ValidationContext` and `Dictionary<string,string[]>` errors; 11.0.0 uses `ServiceProvider` and `ValidationError` objects. The adapter has two `#if NET11_0_OR_GREATER` blocks. Versions come from `MsExtVersion` per target framework.
- A message with no validation metadata makes the validator throw `InvalidOperationException` (fail closed) instead of passing. A message that has `[ValidatableType]` but no `AttributeValidator` class is not validated at all; nothing detects that case yet.
- Not verified: Native AOT behaviour of `Sinew.Validation`; the `manifest-gate` job on GitHub; the `npm --prefix docs run build` result is stated in the final report. No coverage was measured.
- Doc claims found false against the code: `dotnet sinew` (the tool command is `sinew`, installed as a tool); `--project`, `--format`, `diff`, `topology`, `quarantine`, `schedule`, `store` options and commands (`quarantine` and `topology` were built later); `Sinew` depends on `Microsoft.Extensions.Validation` (now `Sinew.Validation` does); attribute validation without registration.

## Implementation, stage 3 (decisions taken while building; review against the design)
- **Saga store folded into the transaction.** The design's `ISagaStore` is not a separate interface. `LoadSagaAsync`, `InsertSagaAsync` and `UpdateSagaAsync` are on `IStoreTransaction`, with the explicit transaction instead of an ambient `IUnitOfWork`, so the saga write, outbox rows and inbox record share one transaction without ambient state. `PurgeSagasAsync(maxRecords)` is on `IMessageStore` and takes the purge time from the store's clock, not a `purgeBefore` argument. `SagaRecord.TimeoutId` is a `Guid?` (the outbox message ID of the timeout), not a `ScheduledMessageId`.
- **Transaction scope.** There is no `IUnitOfWork` yet. The consumer opens one `IStoreTransaction` per delivery and passes it to handlers as `ConsumeContext.Transaction`. `PostgreSqlMessageStore.Join` adopts a transaction the application already opened.
- **Saga write before effects.** The runtime writes the saga record first and stages effects afterwards. The design lists effects first (step 7) and the write at step 9. Reordered so a version conflict leaves nothing staged and the handler can be re-run inline. The timeout message ID is chosen before the write (`StageOptions.MessageId`, added) so it can be stored in the same write.
- **No generator for sagas.** Sagas are registered explicitly with `SagaDefinition<TSaga, TState>`: name, state `JsonTypeInfo`, a correlation function per message type and handler lambdas. `[Saga]`, `CorrelateBy`, analyzers SNW0401 and SNW0402 and generated dispatchers are not built. The correlation function returns a string; the framework does not set the state's correlation property.
- **Not-found retry uses the consumer's retry.** A non-starter that finds no instance throws inside the handler and the consumer retries it with its normal backoff, within `NotFoundRetryWindow` measured from the envelope time. The design retries "through the store without parking the key"; there is no key parking in this stage, so the difference is invisible. A message past the window with no `NotFound<T>` handler is rejected as `SagaNotFound`; the design quarantines it, and there is no quarantine store.
- **`RejectMessageException`** (public) lets a handler refuse a message without retry. Not in the design; needed for `SagaNotFound` and available to users.
- **Consumer transaction on every delivery.** The consumer begins a store transaction even with `HandlerIsIdempotent`, because handlers write through it. With `DedupeStrategies.HandlerIsIdempotent` the dedupe step writes nothing.
- **Dedupe strategies.** ADR-003's pluggable dedupe is `IDedupeStrategy` with two built-ins, `Inbox` and `HandlerIsIdempotent`. The per-layer design (broker, consumer, saga, replay) is not built; the saga layer is the `RecentMessageIds` check.
- **Metric attributes.** `sinew.duplicates` and `sinew.consumer.handled` carry `sinew.consumer` (the consumer name) because this stage has no routes; the design's `route` is not emitted. Saga counters carry `sinew.saga`, where the design says `saga`. `sinew.relay.sent` and `sinew.relay.lease.lost` carry `sinew.shard` only; `sinew.store` is not set.
- **Relay lease resource names** are `relay:{shard}`, shared by every relay instance of one store. Two services must not share a database schema, or they would share leases. `SenderDescriptor.Route` and `Destination` are both the logical destination name for the relay's senders.
- **Outbox sequence order is commit order (fixed on `wt/outbox-order`, roadmap 0.6).** The PostgreSQL store used to draw the sequence at insert, so two transactions staging one ordering key could commit in the opposite order and be claimed out of sequence order. The sequence is now drawn at commit by a deferred trigger under an advisory lock that lasts until the transaction is visible. This replaces the visibility watermark the roadmap proposed, because a relay cannot learn the lowest uncommitted sequence on PostgreSQL; reasons and alternatives are in ADR M2. Decisions to review: schema version 2 (version 1 is refused, no upgrade, since no release used it); one lock per outbox, so staging throughput is bounded by commit latency (about halved at 16 concurrent stagers in a local measurement); the claim throws on a row without a sequence. The in-memory store already assigned at commit. The SQL Server and EF Core stores have not been built and must meet the same invariant (kit case CK-S19).
- **Unreadable envelope.** A claimed row whose stored envelope cannot be parsed blocks its shard until an operator fixes the row. Parking it in the quarantine is opt-in (ADR M18).
- **Envelope.** Stored as JSON with format version 1; no compact binary form. Expiry counts from the delivery time, not the staging time, so a delayed message is not born expired.
- **Conformance kits are subsets.** Transport cases CK-T01 to CK-T05 and store cases CK-S01 to CK-S06, CK-S09, CK-S10, CK-S11 (cancel before claim) and CK-S18. Offset checkpoints, receipts, quarantine, tenant isolation, retention and CDC are not covered. The mutation sensitivity of the kits was checked by hand for the SKIP LOCKED case and the inline saga retry only.
- **Packages.** `Npgsql` (PostgreSQL licence) has no Microsoft alternative for PostgreSQL. `Testcontainers.PostgreSql` (MIT) is test-only. `System.IO.Hashing` (Microsoft, MIT) provides XxHash128 and XxHash64. The PostgreSQL integration tests pin the image `postgres:17.6-alpine`.
- **Saga state versioning gaps.** Unknown-member preservation, `StateSchemaVersion` upgrades and `Supersedes` are not built. `StateSchemaVersion` is stored (always 1).
- **No hosted services.** Nothing runs the relay, the saga purge or inbox and outbox retention on a schedule. `OutboxRelay.RunAsync` is a loop for the host to start.

## Implementation, roadmap 0.1 dispatcher to outbox (decisions taken while building; review against the design)

The reasoning and the options are in [ADR M1](../adr/M1-dispatcher-to-outbox.md). The decisions that differ from the design text or that the design left open:

- **Transaction discovery is a scope-bound accessor, not a unit of work.** The design has a `[Transactional]` unit-of-work stage that owns the transaction. It is not built. `StoreTransactionAccessor.Use(transaction)` is what the application (and later the unit of work) calls; `PublishAsync` reads `Current`. No `AsyncLocal`, no new `IDispatcher` member.
- **Registration is `AddSinewMessaging(m => ...)`, not `AddSinew(o => o.UsePostgreSql(...))`.** The core package cannot reference messaging, and store and transport packages extend `SinewMessagingBuilder`. `UsePostgreSql` takes an `NpgsqlDataSource` (or a factory), not `connectionStringName`; configuration sections are not built. Guide pages that show the design form say it is planned.
- **No transaction in scope: own short transaction, as the design says.** Durable but not atomic, so it is counted (`sinew.outbox.publish`, tag `sinew.staging`). Throwing was the alternative; a strict mode can be added later without breaking callers. SNW0202 is not built, so a forgotten `Use` is silent apart from the counter.
- **`sinew.outbox.publish` is not the design's `sinew.outbox.staged`.** The design counts committed rows with a `route` tag. A joined transaction can roll back after `PublishAsync` returns, so the new counter counts at staging time and says so. `sinew.outbox.staged` is still not emitted.
- **The dispatcher seam is internal** (`IIntegrationEventPublisher`, `InternalsVisibleTo` to `Sinew.Messaging`), and `Sinew.Messaging` now references `Sinew`. Nothing public was added for the seam.
- **An integration event never runs local handlers; with no messaging configured it throws.** The design says handlers in the same service consume it through the durable-local transport. That transport and the consumer host are not built, so a generated `IEventHandler<T>` for an integration event is dead code until 0.2. The generator was not changed and does not warn.
- **`AddContract<T>` reads `[Message]` at startup with `GetCustomAttribute<T>`.** The design has the generator emit the registration. The reflection call is on a statically known type, once, outside the dispatch path; it was not checked under a Native AOT publish.
- **The user identity is not copied into the envelope** (`originsub`); the tenant is. The design lists this as an open question.
- **`PublishAsync` does not set correlation or causation.** The dispatcher has no consume context. Inside a consumer handler use `ConsumeContext.StageAsync`.
- **Child scopes do not inherit the transaction.** Parallel event handlers run in child scopes, so an integration event published from one is staged in its own transaction. The design's downgrade of `Parallel` to `Sequential` inside a unit of work is not built.
- **Shards live on the builder** and apply to the stager and the relay; a different `RelayOptions.Shards` throws.
- **Not verified:** Native AOT and trimming of the messaging packages and the sample; behaviour with several concurrent publishers per key (0.6); any broker; EF Core joining (ADR M1 describes the plan, no EF code exists).

## Implementation, roadmap 0.4 scheduling and 0.5 idempotency (decisions taken while building; review against the design)

The reasoning and the options are in [ADR M5](../adr/M5-scheduling-and-idempotency.md). The decisions that differ from the design text or that the design left open:

- **Scheduling is `IMessageScheduler`, not members on `IDispatcher`.** A new `IDispatcher` member breaks every implementer. `ScheduleAsync(message, DateTimeOffset | TimeSpan)` and `CancelScheduledAsync` use the same transaction rule as `PublishAsync` (join the scope's current transaction, or commit in an own short one). The design's `dispatcher.ScheduleAsync` and `dispatcher.CancelScheduledAsync` do not exist.
- **Schedule IDs are text.** `ScheduledMessageId` wraps a string and is the message ID itself (message IDs became strings in roadmap 1.6, ADR M8). An ID that matches no row cancels nothing.
- **Cancel is exact before the claim and a no-op after it; there is no tombstone.** The design's cancellation marker and native-broker cancel are not built. The in-memory store now hides a row cancelled by an open transaction from claims, as PostgreSQL's row lock does; three conformance cases pin it.
- **Recurring state is advanced by a version compare-and-set in the staging transaction, not a lease.** The occurrence ID is a deterministic UUIDv7 from the name and due time. The design's lease, overlap policy, pause, resume, trigger, operator CLI, time zones and orphan marking are not built. `Missed.RunOnce` and `Missed.Skip` are; a tick later than `MissedThreshold` (1 minute) counts as late.
- **Recurring registration is `builder.Recurring(name, schedule, message, missed)` on `SinewMessagingBuilder`,** with a constant message instance, not `o.Recurring<T>(cron, overlap, missed)` with a command type. The design's recurring message is dispatched as a `System` caller; the built one stages an integration event.
- **The cron dialect is small and in-house:** 5 or 6 fields (a 5-field expression has no seconds), UTC, `*` lists ranges steps names, `?` as `*`, Sunday 0 or 7, the Vixie day rule. No `L`, `W`, `#`, years or time zones. No third-party cron library (licences). The design says six fields.
- **`Every(interval)` is anchored to the Unix epoch** and needs whole seconds. The design does not define interval schedules.
- **Store SPI additions are optional capability interfaces** (`IReceiptTransaction`, `IRecurringTransaction`) on the store transaction, tested with `is`, so a store written before them still compiles. The conformance kit gained three cases in `StoreConformanceTests` and two opt-in classes. The PostgreSQL schema script added two tables (`receipt`, `recurring`); the schema version did not change.
- **Receipts: claim, then complete, in one transaction.** A concurrent claim waits for the first transaction (inbox pattern). Result bytes are opaque; the typed executor form uses source-generated JSON. A committed receipt without a result throws. Expiry is claim time plus the window on the store clock; an expired receipt is ignored at claim and replaced; purge only bounds storage. The design's time-partitioned drop is not built, and nothing runs the purge.
- **`IdempotentExecutor` joins the scope's transaction or owns one.** `ConcurrentWait` applies only to an owned transaction; a joined one waits without a limit. A decline in a joined transaction throws. The design's `[Transactional]` unit of work is not built.
- **HTTP idempotency is `.WithIdempotency(requireKey, window)` on the route, not `[Idempotent]` on the message.** 409 for a different request, per the docs. Only 200 and 204 are stored; problems roll back. The scope is route, caller kind, subject, acting-for and tenant. The request hash is SHA-256 of the bound message re-serialized, not the wire body.
- **A replay did not re-evaluate access** (changed in `1.0.0-rc.2`: it runs the access steps of the route first, threat model F18). The design says the receipt is returned only after the access check; the built check runs inside the dispatch, which a replay does not enter. The caller scoping prevents cross-caller reads, not a revoked caller replaying its own success.
- **`Sinew.AspNetCore` references `Sinew.Messaging`.** A route that asks for idempotency with no messaging answers 500 and logs event 101.
- **Settings are `ConfigureIdempotency` and `ConfigureRecurring` on the messaging builder.** The `Sinew:Idempotency:*` configuration keys, `RequireKey` as a global, and `Dedupe:RetentionCheck` are not built.
- **Metrics:** `sinew.schedule.scheduled`, `sinew.schedule.cancelled` (tag `sinew.result`, not the designed `stage`), `sinew.recurring.runs`, `sinew.idempotency.requests` (not the designed `sinew.idempotency.hits`).
- **Keys are text everywhere** (idempotency key, receipt scope, recurring name, schedule ID) because message IDs are becoming strings. The per-consumer "same ID, different payload" setting touches the inbox and is not part of this change.
- **Not verified:** Native AOT and trimming of `Sinew.AspNetCore` now that it references `Sinew.Messaging` (the AOT sample `samples/ShopApi` was not republished); any broker; the cost of a keyed request (no benchmark was run); the EF Core store (it does not implement the two capability interfaces yet).

## Implementation, handler lifetimes and generic handlers (decisions taken while building; review against the design)

- **Attribute, not an assembly default.** `[HandlerLifetime(HandlerLifetime.Singleton | Scoped | Transient)]` on a handler class chooses the lifetime. There is no assembly-wide default: a project-wide singleton default turns every later handler that takes a scoped service into a run-time failure, and the attribute keeps the choice visible. Adding a default later changes nothing that exists. The roadmap said "attribute and/or assembly default"; this is the first half.
- **Handlers only.** The attribute is honoured for classes that implement a command, query, stream or event handler contract; a class is registered once, so its lifetime covers all its contracts. Validators, authorizers, hooks and behaviors stay scoped; the attribute on a class with none of the handler contracts is `SNW0006` (warning) and ignored. An undefined enum value registers scoped.
- **What the build checks.** `SNW0005` (error): a singleton whose largest public constructor takes `IDispatcher`, `ICallerContext`, `ICallerContextAccessor`, the MediatR compatibility `IMediator`, `ISender` or `IPublisher`, or a type this module registers as scoped. Nothing else is checked, because the generator does not see the host's registrations; scope validation covers the rest and a test pins that failure. `SNW0009` (warning): a transient handler that is `IDisposable` or `IAsyncDisposable`, because the container keeps each instance until its scope ends (the repository's own DI rule is never to register a transient disposable).
- **Generator warnings cannot be silenced with `#pragma`.** Facts keep a file position, not a syntax tree, so a diagnostic from the generator has an external location. `SNW0006`, `SNW0008` and `SNW0009` are suppressed through `.editorconfig` severity or `NoWarn`. `Sinew.Tests` lists `SNW0009` in `NoWarn` for one test handler that is a transient disposable on purpose. Reporting against syntax trees would need the trees in the pipeline, which the generator avoids; revisit if suppressions matter.
- **Diagnostic IDs.** The generator uses `SNW0005` to `SNW0009` for these rules. The analyzer catalog reserves other meanings in the same range (and `SNW0003` is already different in code and catalog); renumber when the analyzer work reconciles the catalog.
- **Generic handlers are closed over names written in source.** The generator cannot see types produced by inference, so `Create.Of(product)` with no `Create<Product>` written anywhere has no route and fails with `route-not-found`. The alternative, scanning every invocation for inferred types, was not built. Only the source of the project that declares the handler is read, so a closed type written in another project is not found either.
- **Exact message match.** A generic handler is closed over a closed message whose type matches the handler's message exactly, after inferring the type parameters. A generic handler for a base type or interface of generic events is not supported. A handler for a bare type parameter is allowed for events only (any command or query would match every message), and it is closed over the concrete events of the project, including public events of referenced Sinew assemblies, that satisfy its constraints.
- **Conflicts are errors.** A generic handler and a hand-written closed handler for the same closed message give `SNW0002`; the hand-written one does not win. A closed generic message declared in the project with no handler, including one whose type arguments fail the handler's constraints, gives `SNW0001`, as a non-generic message does.
- **Constraint checking.** Done from facts about each type argument, as `[Use]` behaviors already are, not with `ClassifyConversion` as the design proposed. `unmanaged` on a generic handler is rejected with `SNW0007`; on a behavior it is checked. `notnull` and `allows ref struct` are ignored.
- **Route IDs.** A closed route is identified by the closed name (`Shop.Catalog.Create<Shop.Catalog.Product>`); the pipeline stage lists the open handler name. The `sinew.route` tag stays low cardinality because the set of closed types is fixed at build time.
- **Cost of discovery.** The generator examines every generic name in the source of the project with a semantic query, skipping method names and unbound names syntactically. No build-time measurement was taken.
- **Native AOT.** `samples/GenericHandlers` has a generic command family and a singleton generic handler and is published and run by the `native-aot` CI job. It was published and run on Windows (`win-x64`) here; the Linux job was not run.

## Consumer host and messaging observability (roadmap 0.2 and 0.7; decisions taken while building, review against the design)

The reasoning is in [ADR M3](../adr/M3-consumer-host.md). Where the design text differs or was silent:

- **`UseHost()` is opt-in and `Subscribe` takes no handler.** The design registers handlers per route. The built host delivers to the `IEventHandler<T>` types the generator found, through the generated route.
- **The process span is `process {contract name}`, not `process {destination}`.** One destination can carry several contracts. The `messaging.destination.partition.id` and `sinew.dedupe.result` attributes of the design are not set; `sinew.outcome` is.
- **The `send` span links to each `create` span instead of having a parent.** One batch holds messages of many traces.
- **Trace context uses the envelope's propagated headers.** No envelope field was added. Without a Sinew listener the caller's current activity is carried.
- **The envelope user is not the handler's caller.** The caller is a `Workload` named `consumer:{name}`.
- **The consumer name is the inbox key; a repeated name throws at configuration time.**
- **Stopping lets the relay finish its cycle and run one more.** That sends what handlers staged during the drain. A hard kill does not do this, and leases are not released then.
- **Maintenance purges only saga tombstones.** The store SPI has no retention for inbox or outbox rows. Adding it is a store SPI change, left to the store streams.
- **Health:** the relay check treats "no completed cycle within the lease lifetime" as stalled. A relay whose idle poll is longer than the lease lifetime reports stalled when idle. Backlog age is not part of it because no gauge exists.
- **Message and correlation IDs are strings in new telemetry.** The span tag `messaging.message.id` is formatted from the current GUID header; no new public member or stored column fixes the type.
- **Not verified:** a receiver that fails after start; real process kill; any broker; Native AOT of the messaging packages and the sample.

## Implementation, roadmap 3.3 EF Core store (decisions taken while building; review against the design)

The reasoning and the options are in [ADR M4](../adr/M4-efcore-store.md). Where this differs from the design pages:

- **Tables are not in EF Core migrations.** The design says `dotnet ef migrations add` includes them. They are mapped with `ExcludeFromMigrations`, and `EfCoreSchema` owns an idempotent script, because the trigger, sequence, filtered indexes and collations cannot be written in the model. Applications run `EnsureAsync` or put the script in a migration.
- **No `UseEntityFrameworkCore` inside `AddSinew`, no unit of work.** Registration is `AddSinewMessaging(m => m.UseEntityFrameworkCore<TContext>())`. The application calls `store.Join(db)` and `StoreTransactionAccessor.Use` itself, then one `SaveChanges`. The design's automatic `SaveChanges` after the handler, execution-strategy wrapping of the whole unit, savepoints, `Enlist<T>` and `PerTenant` are not built.
- **The store's own writes are raw SQL on a connection from a context of its own.** EF Core's retrying execution strategy refuses a user transaction held open across calls. This bypasses the application's retry strategy for claims and leases.
- **Message IDs are text columns (interop requirement SG-01/02).** The SPI now uses `string` (ADR M8); `MessageIds` keeps only the helpers for the saga instance ID, which stays a GUID. The design pages say `uuid` and `binary(16)` and are not updated.
- **SQL Server assigns the outbox sequence from the client.** There is no deferred trigger, so a pre-COMMIT step in a `DbTransactionInterceptor` does it under `sp_getapplock`. A transaction that commits without the interceptor leaves rows with no sequence, and the claim throws. Not measured for throughput.
- **`stage_ordinal` column** (not in the design): EF Core inserts a batch in primary key order, so the staging order is stored and used to number rows.
- **Schema version 1.** `schema_version` holds `component = 'messaging'`. The design's per-component versions and SHA-256 script hashes are not built.
- **Package versions.** `Microsoft.EntityFrameworkCore.*` 10.0.15 (net10.0) and 11.0.0 (net11.0), `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4 and 11.0.0, `Testcontainers.MsSql` 4.17.0 (test only), all MIT, Apache-2.0 or PostgreSQL licence. The 11.0 packages are the versions available for the net11.0 target at the time of writing.
- **SQL Server tests need a source.** `SINEW_TEST_SQLSERVER` (a server you run) or `SINEW_ACCEPT_MSSQL_EULA=Y` (container; accepts the licence terms for the person who sets it). Otherwise they skip with a message. Verified on LocalDB only; the container path was not run.
- **Not verified:** the SQL Server container image, editions other than LocalDB, Azure SQL, availability groups and standbys, throughput on either provider, `TransactionScope` and raw `DbTransaction` commits on SQL Server, PostgreSQL other than 17.6.

## Implementation, Azure Storage Queues transport (decisions taken while building; review against the design)

The reasoning and the options are in [ADR M7](../adr/M7-azure-storage-queues.md). The decisions that differ from the design text or that the design left open:

- **One binary frame, Base64 by the client.** The largest message is 49152 bytes of headers and payload, which is what `Capabilities.MaxMessageBytes` declares. The design's size row says 64 KB; that is the Base64 text. The claim-check threshold must leave room for headers.
- **Reject deletes.** Storage Queues has no dead-letter queue and no poison queue was invented. Until the quarantine store (0.3) exists, a rejected message's content is gone from the broker. The design says the framework records the rejection; today that is a log line and a counter.
- **Messages never expire in the queue.** The service default of 7 days is switched off. The envelope's own expiry is enforced by the consumer.
- **A message that is not a Sinew frame is hidden for an hour, not deleted.** A new option, `UndecodableMessageDelay`.
- **Ordering keys are carried, not enforced.** Only descriptors with `Ordered` set are refused. The relay never sets `Ordered`, and the contract registration sets keys on messages, so a keyed contract is not refused today. The consumer host must mark such routes ordered.
- **`SenderDescriptor.Shards` above 1 is accepted** because the relay sets it to the outbox shard count on every route.
- **A too-distant delivery time fails at send, not at startup**, because it is data. The adapter declares `MaxDelay` for the host to check.
- **Queue names are validated, never rewritten**, with an optional prefix and an explicit map.
- **The public constructor takes a client factory**, not a `QueueServiceClient`, because the adapter must set Base64 message encoding on the client options and cannot inspect a finished client.
- **The adapter emits `sinew.consumer.lease.lost` itself**, without the `route` tag, because it is the only place that knows the lease was lost. The consumer host may add the tag later.
- **A send is one request per message.** Throughput not measured.
- **Test image flags.** Azurite runs with `--skipApiVersionCheck` because the SDK's service version is newer than the emulator's.
- **Not verified:** any real storage account (limits, throttling, error codes), Entra ID, throughput, cost, Native AOT and trimming of `Azure.Storage.Queues`.
## Implementation, roadmap 2.3 message-body encryption (decisions taken while building; review against the design)

Full reasoning and options: [ADR M6](../adr/M6-message-encryption.md). The design pages [envelope-and-codecs](../design/envelope-and-codecs.md) and [security](../design/security.md) were updated to say what is built; the earlier wrapped-data-key design is kept there as planned.

- **Direct key model, not envelope encryption of data keys.** The envelope carries a key ID and the provider resolves it to a 256-bit key. The earlier design put a wrapped data key (`encdek`, `enckek`) in every message and a data-key cache in the library. A provider can still implement KEK and DEK wrapping behind the key ID; the library does not. Reason: a smaller public surface and no 300 to 600 bytes per message. Review: does the owner want the wrap model in the library for the Key Vault provider?
- **Opt-in by contract registration (`encrypt: true`), not by an `[Encrypted]` attribute.** Update 2026-12-23: `[Encrypted]`, `[PersonalData]` and SNW0601 are built as a separate item. The attribute has the effect of `encrypt: true` and wins over the registration; the generator reads neither (ADR M6, decision 6).
- **The receiver's contract decides.** A contract marked encrypted refuses plaintext (`EncryptionRequired`); a contract not marked encrypted still decrypts an encrypted message when a key provider is configured. The second half is lenient on purpose, to let producers switch on before every consumer is redeployed. Review: a stricter mode that refuses it.
- **Encrypted envelopes use format version 2; plaintext stays version 1.** The 1.0 plan says "version 1 frozen with a golden-file test"; version 1 is unchanged and its golden file untouched. A reader that predates encryption refuses version 2 as unsupported. The existing test that used version 2 as "newer than supported" now uses 3.
- **`PayloadHash` is over ciphertext.** A hash of the plaintext would store a guessing oracle next to the ciphertext. The cost is `IdConflict` for one message ID encrypted twice; the outbox encrypts once.
- **Associated data binds the message ID as UTF-8 text** (not GUID bytes), the contract name and version, the tenant, and the key ID, algorithm and scheme version. Other envelope headers are not authenticated. The change of ID type to an opaque string (interop requirements SG-01, SG-02) needs no change here. Scheme version 2 adds the expiry (owner decision 2026-12-10, after an outside review); receivers read versions 1 and 2.
- **A provider outage redelivers; it does not reject.** The exception propagates out of `DeserializeAsync`, so a provider that stays down is bounded only by the consumer's delivery limit. Review with the error-policy work (roadmap 0.3).
- **Rotation volume limit is the operator's.** Random 96-bit nonces; rotate at 2^30 messages per key (ceiling 2^32), counted across producers. Sinew cannot count across processes and the per-key metric is not built (it touches the telemetry file another work stream is changing).
- **New dependency:** `Microsoft.Extensions.Configuration.Abstractions` in `Sinew.Messaging` (MIT, first-party), and `Microsoft.Extensions.Configuration` in the messaging tests only.
- **`MessageSerializer.Serialize` throws for an encrypted contract; `Deserialize` refuses an encrypted message.** The key provider is asynchronous, so the synchronous overloads cannot serve them. Callers must use `SerializeAsync` and `DeserializeAsync`; the stager and the consumer now do.
- **Not verified:** independent cryptography review; FIPS-mode crypto; a remote key service; Native AOT publish with the new code; any benchmark.

## Implementation, Azure Key Vault key provider (decisions taken while building; review against the design)

Full reasoning, options and the not-verified list: [ADR M9](../adr/M9-azure-key-vault-key-provider.md), Proposed. The guide is [Key Vault key provider](../guide/security/key-vault.md).

- **Wrapped data keys live in a configuration catalog, not in the envelope and not in a library-owned store.** `Keys:{id}` holds the wrapped key, `CurrentKeyId` names the current one, as `ConfigurationMessageKeyProvider` does. The earlier design put the wrapped key in every message; M6 rejected that for size. Review: the owner may want a library-owned catalog (Key Vault secret, blob, table) before 1.0.
- **No re-wrap operation.** A Key Vault key version cannot be retired while a data key it wrapped is still needed. Review: required for 1.0?
- **`DefaultAzureCredential` only; no `TokenCredential` overload.** Follows the brief (managed identity, no secrets). Cost: sovereign clouds and custom authority hosts are not configurable. `AZURE_CLIENT_SECRET` in the environment can still be picked up by `DefaultAzureCredential`.
- **Package `Sinew.Messaging.KeyVault` in a new `src/Providers` folder**, not `Sinew.Cloud.Azure` as the design pages said. A service that wants Key Vault does not pull the Blob SDK. The planned `Sinew.Cloud.Azure` keeps only the Blob claim-check store. `docs/reference/packages.md` was updated.
- **The Key Vault key is configured without a version and a wrapped key must name a version of exactly that vault and key.** A catalog value that names another host is refused before any call, so a changed value cannot send the Entra ID token elsewhere.
- **RSA-OAEP-256 only.** RSA1_5 is excluded. AES key wrap (Managed HSM) and EC keys are not supported.
- **Cache: absolute lifetime (15 minutes), at most 64 keys, no stale-if-error.** An expired key is never served when Key Vault is down; revocation then does not depend on Key Vault's health. The cost is that an outage longer than the remaining lifetime stops sends and receives that need an uncached key. Unwrapped keys are not zeroed on eviction.
- **A wrapped value is not bound to its key ID** (Key Vault RSA-OAEP has no label). Someone who can write configuration can put one wrapped key under another ID. Documented in the ADR and the guide.
- **Failures are exceptions, including a corrupt catalog value and a disabled key version.** `null` (`UnknownKey`) is only for an ID absent from the catalog.
- **Docs that describe the earlier Key Vault design** (`Encryption:Provider`, `Encryption:DataKeyCacheTtl`, `sinew.encryption.kms.duration`, `Sinew.Cloud.Azure` with the provider) were marked as design where they stand, not rewritten.
- **New dependencies:** `Azure.Security.KeyVault.Keys` 4.10.2 and `Azure.Identity` 1.21.0 (Microsoft, MIT), pinned in `Directory.Packages.props`.
- **Pre-existing, not changed:** `docs/engineering/stages.md` has the EF Core store table under the "Message-body encryption" heading (a merge artefact on `develop`).
- **Not verified:** any real Key Vault (no emulator exists); an independent cryptography review; Native AOT and trimming with the Azure SDK; sovereign clouds; FIPS; throughput and throttling.
## Production hardening (decisions taken while building; review against the design)

- **Locked mode is tied to `ContinuousIntegrationBuild` and to the .NET 11 SDK being present**, not to a flag every developer passes. The lock files hold both the `net10.0` and the `net11.0` graph, so a restore with only the .NET 10 SDK cannot match them. The cost: the `.NET 10 SDK only` CI job restores unlocked, and a developer with only SDK 10 rewrites the lock files locally and must discard that.
- **The AOT samples publish without `-r`** and list `RuntimeIdentifiers` instead (`linux-x64;win-x64`). A command-line runtime identifier is a global property: it reaches every referenced project and fails their locked restore. Adding macOS or ARM runners means adding the identifier to those projects and regenerating their lock files.
- **`IsTrimmable` is set on the four messaging packages** because `samples/MessagingAot` published with Native AOT and trimmed (JIT) with 0 warnings and ran. That run covers the paths listed in [stages](../engineering/stages.md#production-hardening), not the whole package. Native AOT and trimming were not run on `net11.0`.
- **The AOT smoke checks the failure path of a real client without a service** (a closed port must produce a socket error, not `NotSupportedException` or a type-initialization failure) and runs end to end against PostgreSQL and Azurite where CI provides them. The Azurite and PostgreSQL images in the CI job are pinned by digest; update the digest and the tag comment together.
- **`docs/introduction/target-frameworks.md` said CI ran Native AOT and trimming with warnings as errors on each target.** CI runs them on `net10.0` only. The page now says so.
- **Package tests read the packages through `SINEW_PACKAGES_DIR`** and skip when it is not set, so `dotnet test --solution` stays fast for developers. CI and the release job set it, and the tests fail (not skip) when the folder is empty.
- **"Embedded PDB" read as: portable PDBs in the `.snupkg`, with untracked sources embedded.** The alternative, `DebugType=embedded`, puts the PDB in every assembly, grows the packages and makes the `.snupkg` redundant. Say so if the owner meant that.
- **The `aot` package tag follows `IsAotCompatible`**, not the other way round, and the flag is a claim only where a published run backs it. `Sinew.Validation` had the flag and no run, so the flag and the tag were removed on the owner's decision of 2026-12-07 (`AotClaimTests` now lists it as not claiming).
- **The reproducibility check compares assemblies, not `.nupkg` bytes.** NuGet writes zip timestamps, so two packs of one commit differ in the container but not in the assemblies. It needs `git clean` between the packs, because a stale non-CI build makes one assembly differ for a reason that is not a determinism bug.
- **`dependency-review` uses a deny-list of licences**, not an allow-list, because the docs site's npm tree has many licences (ISC, BlueOak-1.0.0, Python-2.0, CC0-1.0) that an allow-list would reject on its first run. Unknown licences are still a manual check.
- **The README badge now says "Native AOT: dispatch and messaging"** instead of "ready", because the EF Core store, the testing kit and the MediatR compatibility package do not claim it.
## Implementation, roadmap 1.9 direct publish, telemetry and Entra app-only callers (decisions taken while building; review against the design)

Full reasoning and options: [ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), Accepted.

- **Direct publish is its own interface plus a per-route switch**, not a flag on `PublishAsync`, because `PublishAsync(evt, ct)` has no options parameter. The brief says "per-route or per-call"; both exist.
- **A delayed message is refused by a direct publish.** The brief does not say. Sending it at once would contradict the caller, and nothing can hold it.
- **The send exception is not wrapped.** A caller that handles `SendBatchException` or a broker exception keeps working. A cancelled call is not counted as sent or failed.
- **`messaging.message.conversation_id` carries the correlation ID.** The delivery count keeps the existing name `sinew.attempt` instead of a convention name, so existing dashboards do not break.
- **The business key value is on spans** (it already was on `process`) and is left out of the log scope. A key that is personal data reaches the trace backend; the docs tell adopters to key by an opaque ID.
- **The trace context property is a decorator over the wire profile, set once for every route.** The brief says "configurable broker property (works with wire profiles)"; per-route names are not offered. The outbox keeps `traceparent` so a rename needs no migration.
- **`Diagnostic-Id` as the example property name** comes from the Azure Service Bus client convention, which was not checked against a real namespace in this work.
- **The log scope opens in `EventDelivery`, not in `MessageConsumer`**, so a handler registered directly on a consumer has no scope. This kept the consumer lifecycle work, which another stream is changing, free of edits.
- **Relay gauges only.** Backlog gauges need a store query and consumer gauges need a consumer change; both are listed as remaining under roadmap 0.7.
- **The Entra option denies an app-only token with no `azp` or `appid`.** The brief says "`azp` or `appid` in an allowlist", which a token with neither cannot satisfy. Without a client claim, report-only falls back to the subject for the caller name.
- **Report-only passes a denied token as a service caller**, since the brief says "lets the call through" and a call needs a caller. An empty allowlist is refused unless report-only is on.
- **`idtyp` other than `app` means not app-only** even without `scp`, as an extra guard against treating a person's token as a service. The brief does not mention `idtyp`.
- **The metric has no application ID tag**; the ID is in the log. App IDs are bounded in practice, but the metric rule is "never identifiers".
- **New test dependency:** `Sinew.Interop.Tests` references `Microsoft.Extensions.DependencyInjection` (MIT, already pinned centrally); its lock file changed.
- **Not verified:** a real broker, a real Entra token, Native AOT and trimming of the new code, any benchmark.

## Implementation, roadmap 1.6 string identity and wire profiles (decisions taken while building; review against the design)

Full reasoning and options: [ADR M8](../adr/M8-string-identity-and-wire-profiles.md). The design pages [envelope-and-codecs](../design/envelope-and-codecs.md) and [message-store-schema](../design/message-store-schema.md) describe `Guid` and `uuid` IDs as the design; only the `id` row of the envelope page was updated.

- **The ID limit is 128 UTF-16 code units, not bytes.** It matches `nvarchar(128)` and the Service Bus message ID. Empty values and control characters are refused too. The error never contains the value.
- **No truncation, ever.** A value over the limit is an error at staging. A receiver applies the same rule to IDs it reads from a foreign message.
- **The default ID is `Guid.CreateVersion7` in `"D"` form.** `ConsumeContext.IdempotencyKey` is `consumer:id` with that text (it was the 32-digit form), and the shard hash input for a default ID changed with it. Nothing had shipped.
- **PostgreSQL schema version 3 has no upgrade from 1 or 2.** Those were never released. The saga instance `id` stays `uuid`.
- **The in-memory store now enforces unique (tenant, message ID) at commit.** It did not before, and `Redelivered_event_runs_the_handler_once` relied on that. The test now simulates the duplicate delivery at the broker.
- **The EF Core model gives outbox keys an ordinal comparer.** The SQL Server provider's tracker compared string keys case-insensitively and a joined context could not stage `Order-1` and `order-1`.
- **The business key is two envelope attributes**, `businesskeyname` and `businesskey`, with the same ID rule. Precedence: `StageOptions.BusinessKey`, the marked property, the inherited key. `[BusinessKey]` is read by reflection per staged message, cached at registration; a generator is the alternative. Two marked properties fail at registration.
- **Outbound wire names must be lower case now.** The rule was documented and not enforced. `inboundOnly: true` allows any case and cannot be staged.
- **The profile applies at send and read time, not at staging.** The outbox keeps Sinew's own envelope. The stager only validates. A hand-built stager, relay and consumer must be given the same `WireProfiles`.
- **`PlainPropertiesProfile` default property names are neutral guesses.** The brief's example contract was not in the repository. Fix them against a recording.
- **Type sources default to the type property, then the native subject**, and a disagreement rejects the message. This is the order the brief asks for; no recording shows what real partners do.
- **`EmptyBodyAsObject` is off by default** because it changes how a real `{}` payload reads, and `JsonContractCodec` cannot decode an empty payload. The acceptance tests use a zero-byte codec.
- **A tenant is refused at staging when the profile has no tenant property**, rather than being dropped. Same for an encrypted contract and for a body together with a claim check pointer.
- **The changed-payload setting is a dedupe strategy** (`InboxAcceptingChangedPayload`), not a flag. An out-of-order older payload is accepted as another change.
- **The Azure Storage Queues transport ignores the native subject, correlation ID and message ID** a profile sets. Its frame carries headers and payload only.
- **Acceptance fixtures are synthetic.** They are invented from the brief's description. No real recording was tested, and no broker-side filter ran.
- **Not verified:** Service Bus, Native AOT and trimming of `Sinew.Interop`, any benchmark of the reflection per message, `text` against `uuid` index behaviour at volume.

## Implementation, roadmap 1.7 and 0.3 consumer lifecycle, failure policies and quarantine (decisions taken while building; review against the design)

Full reasoning and options: [ADR M10](../adr/M10-consumer-lifecycle-and-failure-policies.md). The design pages [consumer-host](../design/consumer-host.md) and [transport-spi](../design/transport-spi.md) describe parking, a quarantine table with other columns, and `IQuarantineOperations`; only a note was added to each.

- **`OnSucceeded` also runs for an inbox duplicate.** Skipping it would lose the hook for good when a delivery committed and then failed in the hook. The hook is at least once; `IsDuplicate` and `IdempotencyKey` are given for that.
- **A failing `OnFailed` does not change the decision.** A failing quarantine write does: it propagates and the message is not rejected, because a reject can delete the message.
- **`SettlementDecision` gained two optional constructor parameters.** Source-compatible, binary-incompatible; nothing has shipped.
- **The legacy retry settings build the default policy without the factory's argument validation**, so a configuration that worked before still does.
- **Only the exception type name goes into settlement properties.** Exception messages can quote payload content.
- **Replay restarts the delivery count at 1** and runs the subscription's own consumer, including its hooks. It does not re-quarantine a message that still fails, because the active record makes the add a no-op.
- **Quarantine is opt-in, default off.** There is no retention, so a default-on table would grow in every deployment.
- **The quarantine record holds the payload as received.** Plaintext on the wire is plaintext in the table. The envelope blob is versioned JSON; a reader refuses a version it does not know (`Unreadable`).
- **The PostgreSQL schema version was not bumped.** The table is added by `CREATE TABLE IF NOT EXISTS`; a database created before gets it the next time the schema script runs. No upgrade or downgrade script was written or run.
- **The quarantine unique key is (tenant, consumer, message ID) among active rows.** An unreadable envelope has no ID and is always added.
- **Roadmap 0.3 is only partly met.** Met: a rejected message is parked and other messages continue; replay exists as a service. Not met: the CLI replay command, the circuit breaker, per-exception rules beyond a custom policy, and parking a key.
- **The Storage Queues lost-lock test was green when first written.** It characterises behaviour the transport already had, so it did not drive any change.
- **Not verified:** Service Bus, Native AOT and trimming of the new code, any benchmark, behaviour of the PostgreSQL partial unique index under heavy concurrent rejection beyond the conformance cases.

## Batch processing and ordered consumption (ADR M13, Accepted)

- **The batch is the atomic unit; isolation reruns each message alone.** A failing batch of N costs up to N + 1 handler runs. Chosen over a transaction per message because a batch handler exists to do one bulk write.
- **Batches are per tenant.** The handler runs as one tenant's workload caller. With many tenants the shared receiver slots make batches close by time more often.
- **One span with links per batch, no per-message spans.** A message's trace links to the batch span; it has no child span for its handling.
- **`MaxBatchSize` is declared by no transport.** Storage Queues fetches 32 per poll, but that is the adapter's choice, so no limit is enforced there. A host check exists and is tested with a wrapper transport.
- **A batch runs under its first message's cancellation token**, and a stop can wait up to `MaxWait` for a partial batch. A message already in a running batch cannot be withdrawn; its redelivery is an inbox duplicate.
- **Not built:** item-level reject, ordered batches, `[Batch]` and `[Dedupe]`.
- **The generated module registers batch handlers under a service key (2026-12-23), and the host uses a registration without a key first.** An application that registers its own handler keeps it, whatever the order of the calls. Review: two candidates in one project that are registered from another project are the new build error SNW0018 (ADR M13, addendum).
- **Ordering is per process or active consumer.** The in-memory transport declares `SingleActiveConsumer`; it is the only transport here that accepts an ordered subscription, and it was tested only in memory.
- **A retried ordered message is retried in the process, holding its key and receiver slot.** A policy that never gives up parks the key for ever; this is not capped on purpose.
- **After a consumer exception the key is held until the failed message returns or `RetryMaxDelay` passes.** A property test found the overtaking this prevents. A transport that redelivers later than the expiry can still be overtaken.
- **The in-memory ordered receiver pauses after a sink failure** until every delivery in flight has returned, including other keys'.
- **The relay sets `SenderDescriptor.Ordered` only for `KeepOrder(destination)`** and for the destinations of ordered subscriptions the process runs. It is not derived from a contract's ordering key.
- **A scheduled message is ordered by due time**, not staging order.
- **Not verified:** any real broker, Service Bus, Native AOT of the new code, benchmarks.
## Service Bus transport and Functions adapter (roadmap 1.8)
- **Sessions come from the destination mapping** (`requiresSession`), because the consumer host never sets `Ordered` on routes or subscriptions. A transport cannot learn that a destination needs ordering from the host today.
- **The default topology mode is `Existing`**: nothing is created, and a host start fails with the entity name when one is missing. Creating is opt-in (`CreateMissing`).
- **`ExistingUnchecked` exists** because reading entity settings needs the Data Owner role (or management actions), which a send and receive identity does not have.
- **`UseAzureServiceBusEmulator` is the only connection-string entry point** and refuses a string without `UseDevelopmentEmulator=true`.
- **Delayed retry**: queues send a scheduled copy under a new message ID (duplicate detection would drop the old ID); subscriptions and sessions hold the lock. The copy carries `sinew.origin-message-id` and `sinew.redeliveries`; header names starting `sinew.` are refused on send.
- **No time to live is set on sent messages**, as for Storage Queues.
- **`MaxMessageBytes` is an option** (256 KiB), not read from the namespace tier.
- **Package placement**: `src/Transports`, next to the other transports, not `src/Providers` as the brief said.
- **The Functions adapter drops retry delays** (abandon at once) and refuses `Deferred`; it needs auto-complete off, which it cannot detect. `SubscriptionSinks` was added to `Sinew.Messaging` so a host without receivers gets the same consumer.
- **Azure.Messaging.ServiceBus 7.20.1 is pinned**, although 7.21.0 exists; 7.20.1 is what was restored and tested. Raised to 7.21.0 on 2026-12-31.
- **Not verified:** the emulator (including its management port), a real namespace, a Functions host, Native AOT.
## Implementation, retention, observability gauges and receiver supervision (roadmap 0.2, 0.3 and 0.7; decisions taken while building, review against the design)

Full reasoning and options: [ADR M14](../adr/M14-retention-and-receiver-supervision.md).

- **Retention is off except for expired receipts.** Deleting sent rows, inbox records or quarantine records loses information, so each needs a setting. Receipts are already ignored when expired.
- **The inbox window has a one-hour minimum**, checked at host start. The number is a guard against a mistake, not advice; the guide says to use days.
- **Outbox age counts from a new `sent_at` column.** A row sent before it existed is counted from `due_at`, so it is deleted slightly early.
- **The PostgreSQL schema version was not bumped.** The script adds the columns with guarded statements. A test covers the upgrade of the old layout; no downgrade exists.
- **The EF Core store now has quarantine.** This reverses a choice in ADR M10. The adopter adds the `quarantine` table in their migration; a missing table fails at the first write, not at start.
- **`ReplayAsync` and `DiscardAsync` require an actor string**, a breaking change to two public signatures. The actor is recorded, not authenticated.
- **A retention delete on SQL Server does not wait for a transaction recording an adjacent inbox key** (the duplicate check takes an application lock on the key). The kit case still uses non-adjacent keys, from when it was a key-range lock.
- **The backlog gauges have no value, not zero, when the store or transport cannot report one.** Every sampling instance reports the same value.
- **`TransportActivities.StartSettle` is public API** so transports can emit the span; it parents on `traceparent`, so a renamed trace property gives a new trace.
- **Baggage is off by default** and capped at 8 KiB.
- **A receiver is supervised only if it implements `IFaultReportingReceiver`.** The first start still fails the host. The Storage Queues receiver reports only a fault it cannot retry itself.
- **Not verified:** any real broker, SQL Server other than LocalDB, a delete on a very large table, the Storage Queues fault path, Native AOT of the new code.

## Implementation, roadmap 1.10 interop acceptance suite (decisions taken while building; review against the design)

User page: [Interop acceptance suite](../guide/messaging/interop-acceptance.md).

- **Synthetic fixtures, labelled in the file name, the `origin` field, the test display name and a comment.** No recording from a real system exists in the repository. The example contract is the one `InteropAcceptanceTests` already used (an order platform and a partner fulfilment system); the brief itself was not available, so it is an assumption that this shape matches it.
- **The suite stays in `Sinew.Interop.Tests`.** A new project was not justified: the extra references (Service Bus transport, Functions adapter) and the linked fakes cost less than a second project that would repeat the profile and contract helpers.
- **The fake Service Bus client files are linked from `Sinew.Transport.AzureServiceBus.Tests`**, not copied and not made a shared project. One fake serves both suites; a change to the fake is seen by both. The price is that the interop project compiles files it does not own.
- **A subscription filter is evaluated by a test-local evaluator.** It covers the documented comparison, `AND`/`OR`/`NOT`, `IN`, `LIKE`, `IS NULL`, `EXISTS` and the `sys.*` properties. It treats a comparison with a missing property as false and compares strings case-sensitively with exact property names. All of that is a reading of the documentation, not a check against the broker.
- **Recorded fixtures check the read side only**, through the transport and the plain-properties profile, because decoding needs the adopter's message types. A write-side fixture format was not designed.
- **The recorded folder is empty and its test skips with a reason.** A failing or silently passing placeholder would misstate what was tested. `Assert.Skip` shows in the report as a skip.
- **A recorded fixture must say `origin: RECORDED`; a synthetic one must say `SYNTHETIC` and carry the `SYNTHETIC-` prefix.** This is a label check, not proof of provenance.
- **Fixtures are read from the output folder** (copied by the project file), never through a source path, because CI rewrites those. A deleted fixture stays in an old output folder until a clean.
- **A timestamp application property becomes round-trip UTC text (`O` format).** A `DateTime` of unspecified kind is taken as UTC because AMQP timestamps are UTC. Other typed values still go through `Convert.ToString` with the invariant culture (`True`, `1.5`, digits).
- **The Functions single-receiver test registers the fake-backed transport as the worker's `ITransport` by hand**, since `UseAzureServiceBus` needs a real credential. It asserts on the fake client's receiver list, with a control that proves a receiver would show there.
- **Not verified:** a real recording, the emulator, a real namespace, a Functions host, broker-side filter behaviour including case rules for property names.
## Aspire shop sample (D5)

- **Aspire 13.6.5, not 17.x.** The 13.x SDK takes the dashboard and orchestrator from NuGet packages. The 17.x line needs the Aspire CLI bundle (a separate install of several hundred MB) and marks the AppHost SDK obsolete. The warning ASPIRE010 is suppressed for that reason. Move both together when the sample moves.
- **The AppHost is restored without locked mode.** Its lock file records the operating system it was written on (`win-x64`); a locked restore on Linux fails with NU1004. The other sample projects are locked.
- **`SinewMessagingBuilder.AddSagaTimeouts(destination)` was added** (public API) because the saga timeout contract could only be registered through an internal path. Review the name.
- **The saga is hosted by the sample, not by the consumer host.** `QuarantineService` cannot replay the saga's consumer for that reason.
- **Development sign-in is a header** (`X-Demo-Claims`), registered only when the environment is `Development`. It is a stand-in, not authentication.
- **Keys and the Azurite account key are random per run** and are never written to a file.
- **The design page marks three decisions as inferred** (three services, in-process tests, header sign-in): no file records the author's reasons, so the page gives the trade-offs and says so. The alert thresholds on that page are suggestions, not measured values.
- **The three diagrams were made with archify** and their JSON sources are in `docs/_authoring/diagram-sources`. The order sequence is taller than one screen, which the archify visual check reports as an overflow at 1440x900; it was kept as one diagram.
- **Not verified:** a Linux run of the AppHost, a cloud run, a real storage account, Service Bus, Key Vault, `net11.0`, the dashboard pages (traces, metrics), and the test skip path without Docker.

- **Release readiness (gates 1, 3, 9, 10):** the 12-month window for security fixes in `SUPPORT.md` is a proposal, not a decision. The Npgsql licence (PostgreSQL licence) is allowlisted as BSD-equivalent; the owner has not confirmed that. Closed-source Microsoft packages that only reach test and build graphs are allowlisted with a justification and flagged as a rule violation to decide. The owner counts the outside reviews of 2026-12-10 as the threat model's independent review (gate 3); it was not a dedicated cryptography review.


## Service Bus emulator run
- **The emulator tests are opt-in and live in a nightly workflow, not the default build.** The suite takes about four minutes plus image pulls, and it has not run on a hosted runner often enough to call reliable. `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y` is the owner's licence acceptance of 2026-12-07 for the emulator and SQL Server images, which are pinned by tag (digests are in the fixture's comments).
- **Testcontainers.ServiceBus 4.17.0 (MIT) starts the containers.** The SQL Server password is generated per run and exists only for the throwaway container.
- **The emulator's limits shape the tests, not the transport:** a duplicate window of at most 5 minutes, 50 queues and 50 topics (so tests delete what they create), `Config.json` read only at start (so tests create entities through the management API).
- **A management setting the service rejects (HTTP 400, an `ArgumentException` from the SDK) is reported as a rejected setting**, not as a missing role. Other management failures still name the Data Owner role. Whether the 403 quota error also gets role advice was not checked.
- **`SqlFilterPredicate` matches property names case-insensitively over received messages** because the emulator does; string values stay case-sensitive. The real service was not checked.
- **Not verified:** a real namespace, Entra ID sign-in, 401 and 403 exception types, the `UseAzureServiceBusEmulator` registration, `CancelScheduledMessageAsync` (it did not cancel in the emulator in one probe), throughput, a Functions host.

## SQL assets (ADR M15)

- **One store per schema, enforced with owner rows, not with distinct version components.** The ADR allowed either. Changing the `messaging` version row of the EF Core store would have changed what `SchemaTests` reads, and those tests were to stay unchanged. Each store now stamps `store.npgsql` or `store.efcore` next to the `messaging` row and refuses the other's. Revisit if per-component schema versions (see the versioning design) are ever built.
- **Each store assembly has its own `SqlAssets` loader.** A shared internal assembly for about 40 lines was not worth a new package.
- **The release workflow attaches `scripts/sql/*.sql`.** The ADR said scripts are published as release assets; the step is one extra argument to `gh release create`. The workflow has never run.
- **Other design pages still describe the earlier store design.** Pages such as `dispatcher-and-pipeline` and `envelope-and-codecs` mention time-partitioned receipts and `binary(16)` IDs and link to the schema page. They were not changed here.

## OpenAPI description of mapped routes

- **The default operation ID is the route ID**, with its namespace, as the source generator design says. It is long, but it is unique per message and already public as `route` in a problem. `WithName` replaces it.
- **The first mapping of a message keeps the ID and later mappings get none.** Mapping a second version of a route therefore does not change the ID of the first.
- **A body is documented as required only when the binder refuses a request without it.** For a record without `required` members it is optional, although the schema lists its constructor parameters as required. The document follows the binder, not what the author probably meant.

## Callers for endpoints that Sinew did not map

- **`UseSinewCaller()` is one middleware for controllers, Razor Pages and hand-written handlers**, not an MVC filter plus an endpoint filter. It wraps the selected endpoint instead of reading the user, so its place in the pipeline cannot select the wrong user. The alternatives are on the [design page](../design/caller-identity-and-access.md#endpoints-that-sinew-did-not-map).
- **It covers every endpoint once it is on.** There is no attribute to opt one endpoint out. An application that wants less calls it inside `UseWhen` or `Map`. The cost of the choice: an app-only token that is not on the allowlist is counted and logged at endpoints that never dispatch.
- **An internal route can be dispatched from a controller.** The guard accepts any caller for a message without `[Access]`, as it does from any in-process code. The guide warns about it; nothing checks it.
- **There is no default system caller, and no option for one.** `CreateSystemScope(reason)` is the short form instead. The roadmap asked for a default; it would turn a forgotten caller into a system caller.
- **`CreateSystemScope` audits with a log event** (`Sinew.Audit`, event 3, Information), not with a record. The audit sink of the design does not exist. `CallerContext.System(reason)` with `Set` is unchanged and logs nothing, so existing jobs are not audited until they change.
- **SignalR hub methods are not covered**, because a hub method has its own scope. A hub filter would work, but it needs a rule for a connection that outlives its token.

## First start: the database and the tables

- **A recipe, not an API.** Creating a database needs an identity, a server and options that the library does not know, and the locked, idempotent `EnsureAsync` already covers the tables.
- **The database is created without a lock.** The recipe accepts that another instance was first. On PostgreSQL that is `42P04` or `23505`; for EF Core it looks again up to ten times, because SQL Server and PostgreSQL report the race differently.
- **EF Core business tables come from a migration, the Sinew tables from `EnsureAsync`.** An applied migration does not run again, so a later version of the script would need a new one. The script inside a migration stays documented for pipelines that only apply migrations.
- **The migration in `samples/EfCoreShop` is written by hand**, with no designer file and no snapshot, so that one file serves both providers. EF Core then skips its check for model changes without a migration.
- **Nothing checks the tables at start.** The guide points to the relay health check. A start-up check like `VerifyOnStartup` of the Key Vault provider would be new API with a default to decide, so it was not added.

## Claim check, Azure hosting packages and the OWASP assessment

- **A large payload is stored when the relay sends it, not at staging.** The design uploaded at staging. The reasons are in ADR M19.
- **`Sinew.ClaimCheck.AzureBlob` is a package of its own**, as the Key Vault provider is, instead of the `Sinew.Cloud.Azure` the design planned.
- **The hosting packages are in a new folder, `src/Hosting`.** A folder is not API.
- **`UseAzureContainerApps` guesses nothing from the environment** except the replica name. The grace period has to be given when it is not 30 seconds.
- **Event Hubs retries wait in memory, and the consumer host does not change.** The design planned a partition-aware interface. The reasons are in ADR M20.
- **The Cosmos DB store keeps everything in one logical partition.** The 20 GB and 10,000 request units per second are the price of an atomic commit. The reasons are in ADR M21.
- **The scope of an idempotency receipt still omits the issuer (F30).** A change would make retries that cross the upgrade run twice, so it waits for the owner's decision.
- **Denials are logged without the user ID.** The standards allow no personal data in logs. The trace ID of the request leads to the caller where the application logs one.
- **"Pass" is read as: every category was assessed, every defect found was fixed or written down.** OWASP certifies no product.
