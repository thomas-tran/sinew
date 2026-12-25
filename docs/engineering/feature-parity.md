# Feature parity with alternatives

Purpose: check that Sinew includes the features of the alternatives, and find where it does not. Research date: 6 December 2026. Branch: `develop`.

## How to read this page

**Sinew status values**

- **Built**: a type or code path exists in `src/`. The file is cited. Docs alone were not trusted.
- **Designed**: described in `docs/design`, `docs/guide` or `docs/architecture`, with no type in `src/`.
- **Gap**: not in the design either.

**Competitor columns** come from each project's public documentation, fetched on the research date. `Y` means the docs describe it. `-` means the pages read do not mention it, which is weaker than "does not have it". `?` means the page was ambiguous or could not be fetched. Many Wolverine, MassTransit, NServiceBus, Brighter and Rebus pages were not fully read (some URLs returned 404, redirected, or only link to sub-pages), so a `-` for those is low confidence. Verify before quoting any cell outside this repository.

**Stages page.** `docs/engineering/stages.md` was updated after this page was written, so its stage 1 list now agrees with the Built rows below (messaging, ASP.NET Core, the MediatR shim, the CLI and validation exist). The research date above is unchanged: rows were not re-researched.

**Columns:** Wo = Wolverine, MN = Mediator.Net, DR = DispatchR, MM = martinothamar/Mediator, MR = MediatR 12/13, Br = Brighter, Re = Rebus, CAP, MT = MassTransit, NSB = NServiceBus (commercial; only what the docs page read shows).

## Licences

| Product | Licence (as read) | Note |
|---|---|---|
| Wolverine | MIT per `docs/introduction/choosing.md`; not re-verified here | A monitoring add-on (CritterWatch) is described there as commercial in production; not verified here |
| Mediator.Net | Ambiguous: sidebar says Apache-2.0, README section says MIT | Check the repo LICENSE file |
| DispatchR | MIT | |
| martinothamar/Mediator | MIT | |
| MediatR | 12.x Apache-2.0 (not re-verified). Docs read mention licence keys and a 30-day grace period, so recent versions are **commercial or dual-licensed** | `docs/introduction/choosing.md` says 13+ is RPL-1.5 or commercial with a free tier under US$5M revenue; not independently verified |
| Brighter | MIT | |
| Rebus | MIT; Rebus Pro is a paid support and tooling add-on | |
| CAP | MIT | |
| MassTransit | **Commercial from v9** (Massient is named as the company behind v9). The page read gave no price or free-tier terms. `choosing.md` states v8 support ends 31 Dec 2026 and v9 is free without support under US$1M revenue; not verified here | Flag |
| NServiceBus | **Commercial** (the page read did not state the licence; `choosing.md` says RPL-1.5 or commercial) | Flag. Not studied beyond its overview page |
| Sinew | "To decide" per `choosing.md`; repo has a `LICENSE` file | Decision-maker item |

## Matrix

### In-process dispatch

| Feature | Sinew | Wo | MN | DR | MM | MR | Others |
|---|---|---|---|---|---|---|---|
| Request/response, commands, queries | **Built**: `ICommand`, `ICommand<T>`, `IQuery<T>`, `IDispatcher` (`Sinew.Abstractions/Dispatching.cs`) | Y | Y | Y | Y | Y | Br Y |
| Separate command / query / event types | **Built** (same files) | N: no structural split | Y | - | Y | - | |
| Notifications / events, multiple handlers | **Built**: `IEvent`, `IEventHandler<T>`, `EventRoute` | Y | Y | Y | Y | Y | Br Y (`Publish`) |
| Publish strategy sequential / parallel | **Built**: `PublishStrategy`, `PublishStrategyAttribute` | ? | - | - | Y (ForeachAwait, TaskWhenAll, custom) | ? (not on page read) | |
| Custom publish strategy | **Gap** (two fixed strategies; compat shim rejects custom publishers, `Sinew.Compat.MediatR/README.md`) | - | - | - | Y | Y (as documented for 12+) | |
| Stream requests (`IAsyncEnumerable`) | **Built**: `IStreamQuery<T>`, `IStreamQueryHandler`, `StreamRoute`, `StreamAsync` | Y | Y | Y | Y | Y | |
| Stream pipeline behaviors | **Built**: `IStreamBehavior` (`Sinew/Behaviors.cs`) | ? | - | Y | ? | Y | |
| Pipeline behaviors (wrap handler) | **Built**: `IBehavior<,>` with struct `Next` | Y (middleware) | Y (pipes) | Y | Y | Y | |
| Open-generic behaviors, constraint matching | **Built**: `[assembly: ApplyBehavior]`, `[Use]`, `BehaviorMatcher` | - | - | Y | Y | Y | |
| Behavior ordering | **Built**: `Order` on `[Use]`/`ApplyBehavior` | Y | Y | Y (`PipelineOrder`) | ? | Y | |
| Before / after / finally hooks, short-circuit | **Built**: `IBeforeHandler`, `IAfterHandler`, `IFinallyHandler`, `HookResult` (`Sinew/Behaviors.cs`) | Y (`Before`/`After`/`Finally`) | Y | - | Y (pre/post processors) | Y | |
| After-commit hook | **Designed** (`guide/handlers/middleware.md`; no `IAfterCommit` in src) | Y | - | - | - | - | |
| Exception handler / action in pipeline | **Designed** (error policies) | Y (failure rules) | Y (`OnException`) | - | Y | Y | |
| Open-generic handlers | **Built** for closed generic messages written in the project (`Sinew.Generators/OpenGenerics.cs`); inferred-only types and types written in another project get no route; SNW0007 and SNW0008 report the rest. Migration pages state the limits | not supported (per `from-wolverine.md`) | - | Y (notifications) | ? | Y | |
| Handler lifetimes configurable (singleton/scoped/transient) | **Built**: `[HandlerLifetime]` per handler class; the module registers `TryAddScoped`, `TryAddSingleton` or `TryAddTransient` (`Sinew.Generators/EventAndModuleEmitter.cs`). No assembly-wide default | scoped per message; static handlers | - | scoped cache | Y (singleton default, transient, scoped) | transient | |
| Compile-time handler discovery / source generator | **Built**: `SinewGenerator` | N: runtime codegen (Roslyn), `codegen write` for pre-gen | N | ? | Y | N | |
| Compile-time diagnostics (missing/duplicate handler) | **Built**: SNW0001 to SNW0009, SNW0011, SNW0012, SNW0016 to SNW0018 (`Generators/Diagnostics.cs`) | - | - | - | Y (no-handler warning) | - | |
| Convention-based handlers (no interface) | **Gap by choice** (explicit interfaces) | Y | - | - | - | - | |
| Method injection into handlers | **Gap by choice** (constructor injection) | Y | - | - | - | - | |
| Cascading messages from return values | **Designed** (pure handler `Handled<T>`, `from-wolverine.md`) | Y | - | - | - | - | |
| Compound handlers (load / handle split) | **Designed** in part via before hooks | Y | - | - | - | - | |
| Multiple handlers for one command | **Gap by choice** (SNW0002 forbids) | Y (separated mode) | ? | ? | ? | ? | |
| Sticky handlers (pin handler to a queue) | **Gap** (no design found) | Y | - | - | - | - | |
| Native AOT | **Built**: `IsAotCompatible`, `samples/GettingStarted` published AOT (`stages.md`) | Partial (docs say in progress) | - | ? (not on page) | Y | N | |
| MediatR source compatibility | **Built**: `Sinew.Compat.MediatR` (no AOT, no streams, no processors) | - | - | "minimal changes" | - | n/a | |
| Mediator-style `Send(object)` dynamic dispatch | **Gap** (not provided, `Compat.MediatR/README.md`) | Y | - | - | - | Y | |
| Struct / `ValueTask` low-allocation hot path | **Built**; 73 ns, zero allocation, no behaviors (`stages.md`, one machine) | - | - | claims zero | Y | N | |
| Access control per message | **Built**: `[Access]`, `Gate`, `IAccessPolicyEvaluator`, `IResourceAuthorizer<T>` | - | - | - | - | - | |
| Expected failures as values | **Built**: `TrySendAsync`, `DispatchResult<T>`, `DispatchProblem` | partial (`HandlerContinuation`) | - | - | - | - | |
| Nesting depth limit | **Built**: `SinewOptions.MaxNestingDepth` | - | - | - | - | - | |
| Request deadline / cancellation | **Built** in the HTTP adapter (`AspNetCore/RequestDeadline.cs`); gate has `DeadlineExpired` (`Infrastructure/Gate.cs`) | - | - | - | - | - | |

### Messaging core

| Feature | Sinew | Wo | MN | DR | MM | MR | Others |
|---|---|---|---|---|---|---|---|
| Transactional outbox (stage + relay) | **Built** as a library: `MessageStager`, `OutboxRelay`, `IMessageStore` (`Sinew.Messaging/Outbox`). **Not wired** to `IDispatcher.PublishAsync` (`guide/messaging/index.md` says so) | Y | - | - | - | - | MT Y, NSB Y, Br Y, CAP Y, Re (not on page read) |
| Fenced, sharded relay with leases | **Built**: `Lease`, `ILeaseStore`, `RelayOptions.Shards`, backoff + jitter | Y (durability agent) | - | - | - | - | |
| Inbox / duplicate detection | **Built**: `MessageConsumer`, `DedupeStrategies.Inbox`, payload hash conflict check (`PayloadHash.cs`) | Y | - | - | - | - | Br topic only, NSB (outbox) |
| Retry with backoff in consumer | **Built**: `MaxDeliveryAttempts`, `RetryBaseDelay/MaxDelay` (`Consumer/MessageConsumer.cs`) | Y | - | - | - | - | MT Y, NSB Y, CAP Y |
| Per-exception retry policies, schedule retry, requeue, discard | **Designed** (`guide/handlers/error-handling.md`: "no error policy engine") | Y | - | - | - | - | Br Y (Polly), MT Y |
| Circuit breaker | **Built**: `SubscriptionOptions.CircuitBreaker` pauses the receiver (`Hosting/CircuitBreaker.cs`) | Y | - | - | - | - | Br Y, MT Y |
| Dead-letter / quarantine store with replay | **Built**: `QuarantineRejected`, `QuarantineService` (list, get, replay, discard) in all three stores, with a conformance kit. `sinew quarantine` replays many at a limited rate and groups them by cause. Not built: a fingerprint of the exception, bulk discard | Y (table, API, replay) | - | - | - | - | CAP dashboard retry, NSB error queue + ServicePulse, MT (error queue) |
| Fault events (`Fault<T>`) | **Designed** (mentioned in error-handling page) | Y | - | - | - | - | MT Y (from MassTransit docs knowledge, not read here) |
| Poison key parking for ordered routes | **Designed** (`OnPoison.ParkKey`, `partitioning.md`) | - | - | - | - | - | |
| Scheduled / delayed messages | **Partly built**: store contract has `DueAt`, `CancelStagedAsync`; saga timeouts schedule via stager. No dispatcher `ScheduleAsync`. Rest **Designed** (`design/scheduling.md`) | Y | - | - | - | - | MT Y, NSB Y, CAP Y |
| Recurring (cron) messages | **Built**: `Recurring(...)` with `Every` and `Cron`, run by the host with `RunRecurring`; in-memory, PostgreSQL and EF Core stores | - | - | - | - | - | MT via Quartz/Hangfire |
| Cancellation of scheduled message | **Built** at store level (`CancelStagedAsync`) | ? | - | - | - | - | |
| Message expiry / TTL | **Partly built**: `OutgoingEnvelope.ExpiresAt`; **Designed** `ExpiresIn` option | Y (`DeliverBy`/`DeliverWithin`) | - | - | - | - | |
| Envelope with CloudEvents attributes | **Built**: `EnvelopeHeader`, `EnvelopeFormat`, `CloudEventsHeaders` | own Envelope | - | - | - | - | |
| Contract registry, wire names, versions | **Built**: `ContractRegistry`, `ContractKey`, `IContractCodec<T>` (the default JSON codec is internal) | - | - | - | - | - | |
| Other codecs (Protobuf, MessagePack, Avro) | **Designed** (`design/envelope-and-codecs.md`) | ? | - | - | - | - | CAP "various formats" |
| Trace context propagation in headers | **Built** as header allowlist (`CloudEventsHeaders.cs`: traceparent, tracestate, baggage) | Y | - | - | - | - | CAP, Br Y |
| Request/reply over messaging | **Designed** and discouraged (`guide/messaging/request-reply.md`) | Y | - | - | - | - | Br Y, MT Y |
| Fan-out / topics / broadcast to all instances | **Designed** (`topics-and-broadcast.md`); `ConsumerMode.Broadcast` exists in SPI | Y | - | - | - | - | CAP groups |
| Routing by pattern / per-type rules | **Designed** (`routing.md`) | Y (explicit, assembly, namespace, conventions, custom) | - | - | - | - | Re type-based |
| Custom routing conventions API | **Gap** (not found in design) | Y (`IMessageRoutingConvention`) | - | - | - | - | |
| Message type forwarding / renames | **Gap** (versioning design covers wire version only; not the same) | Y | - | - | - | - | |
| Durable local queues | **Designed** (`local-queues.md`) | Y | - | - | - | - | |
| Sequential / parallel local queues, max parallelism | **Designed** | Y | - | - | - | - | |
| Partitioned sequential messaging (per-key order) | **Designed** (`partitioning.md`); store sharding by ordering key **Built** (`MessageStager.ShardOf`) | Y (v5+; local, sharded external, global) | - | - | - | - | MT partitioner |
| Batch handlers | **Built** (updated 2026-12-23): `IBatchHandler<T>` and `SubscribeBatch<T>` with size and time triggers; the generator registers the handler | Y (size, trigger time, coalesce, group) | - | - | - | - | MT: not on page read |
| Claim check for large messages | **Built** (updated 2026-12-25): `UseClaimCheck`, `Sinew.ClaimCheck.AzureBlob` | - | - | - | - | - | MT message data Y, NSB data bus (not on page read), Re (not read) |
| Message-body encryption | **Built** (updated 2026-12-23): `[Encrypted]` or `AddContract(..., encrypt: true)` | ? (404 on page tried) | - | - | - | - | Re / NSB: not verified |
| Compression | **Designed** in part (envelope doc mentions) | ? | - | - | - | - | |
| Broker priority queues | **Designed** (mentions found; not verified as a feature) | - | - | - | - | - | |
| Transport SPI + conformance kit | **Built**: `ITransport`, `TransportCapabilities`, `TransportConformanceTests`, `StoreConformanceTests` | Y (doc on building a transport) | - | - | - | - | |
| Transports built | **In-memory, Azure Service Bus, Azure Storage Queues, RabbitMQ, Azure Event Hubs** (the last added 2026-12-25) and an Azure Functions trigger adapter (`src/Transports/`) | 15+ listed | - | - | - | - | MT 8, CAP 7, Br 8 |
| Transports designed, not built | Kafka, SQS/SNS, Pub/Sub, MQTT, Dapr, PostgreSQL queue, SQL Server queue (`reference/packages.md`) | | | | | | |
| Transports **not designed** | Redis, NATS native, Pulsar, TCP, SignalR transport, external DB tables | Y (Redis, NATS, Pulsar, TCP, SignalR, external tables) | - | - | - | - | CAP: NATS, Redis Streams, Pulsar; Br: Redis Streams |
| Stores built | In-memory, PostgreSQL (`Sinew.Store.PostgreSql`), EF Core on SQL Server and PostgreSQL, Cosmos DB (`Sinew.Store.CosmosDb`, updated 2026-12-25) | PostgreSQL, SQL Server, MySQL, SQLite, Oracle, RavenDb, CosmosDB, Marten, EF Core | - | - | - | - | |
| Stores designed | Dedicated SQL Server, DynamoDB, MongoDB, SQLite | | | | | | |
| Stores **not designed** | MySQL, Oracle, RavenDb | Y | - | - | - | - | CAP: MySQL; Br: MySQL |
| EF Core integration for outbox | **Designed** (`stores/entity-framework-core.md`) | Y | - | - | - | - | MT, NSB, CAP Y |
| Marten / event sourcing integration | **Gap by choice** (`choosing.md` says keep Wolverine) | Y (aggregates, projections, forwarding) | - | - | - | - | MT: Marten saga repo |
| Cosmos / DynamoDB stores | Cosmos DB **Built** (updated 2026-12-25), DynamoDB **Designed** | Cosmos Y | - | - | - | - | |

### Sagas and workflows

| Feature | Sinew | Wo | Others |
|---|---|---|---|
| Saga with start / handle / not-found | **Built**: `Saga<TState>`, `SagaDefinition.StartedBy/Handles/NotFound`, `SubscribeSagas` in the consumer host or `SagaHost` by hand (`Sinew.Messaging/Sagas`) | Y | MT, NSB, Re Y |
| Optimistic concurrency, conflict retries | **Built**: `SagaState.Version`, `SagaConflictException`, `SagaOptions.ConflictRetries` | Y (`IRevisioned`) | |
| Saga timeouts | **Built**: the saga timeout message (internal type, wire name `sinew.saga-timeout`), `OnTimeout`, generation check for stale timeouts | Y (`TimeoutMessage`) | NSB Y |
| Completed-saga retention / purge | **Built**: `Retention`, `PurgeSagasAsync` | Y (`MarkCompleted` deletes) | |
| Saga state storage | **Built**: PostgreSQL + in-memory | Marten, EF, SQL Server, PostgreSQL, MySQL, SQLite, Oracle | MT: 9 repositories |
| Attribute-based saga registration | **Designed** (`guide/sagas.md`); current is explicit registration | convention | |
| Resequencer (out-of-order messages) | **Gap** | Y (`ResequencerSaga<T>`) | |
| Scatter-gather | **Gap**: no first-class design found | Y (pattern) | |
| Several saga types per message | **Gap**: not found | Y | |
| State machines (Automatonymous-style) | **Gap** | - | MT Y |
| Routing slips (compensation) | **Gap** | - | MT Y |
| Durable workflow engine integration | **Designed**: Durable Task, Temporal, Dapr Workflow packages (`guide/workflows.md`, `reference/packages.md`); none built | - | MT job consumers (long-running) |
| Stateful integrations beyond sagas | **Designed** only through the workflow packages above | Sagas only | NSB sagas; MT state machines |
| Saga testing with scheduled timeouts | **Partly built**: saga tests in `Sinew.Messaging.Tests`; **Designed** `PlayScheduledMessages` | Y | |

### HTTP, hosting, operations

| Feature | Sinew | Wo | Others |
|---|---|---|---|
| Minimal API endpoints from messages | **Built**: `MapCommand`, `MapQuery` (`AspNetCore/SinewEndpointRouteBuilderExtensions.cs`) | Y (`WolverineFx.Http`) | MN: no |
| Stream endpoint (SSE) | **Designed**: `MapStream` (`design/http-adapter.md`: not built) | - | |
| ProblemDetails mapping | **Built**: `ProblemWriter`, `HttpFailure` | Y | |
| Caller identity from HTTP | **Built**: `HttpCaller`, `AuthorizationPolicyEvaluator`; `UseSinewCaller` for MVC controllers and hand-written endpoints | - | |
| Idempotency keys on HTTP | **Built**: `WithIdempotency` on a mapped route, with receipts in the in-memory and PostgreSQL stores (not in the EF Core store) | - | |
| HTTP rate limiting (429) | **Designed**, not built (`design/http-adapter.md`) | - | |
| OpenAPI metadata | **Built**: parameters, body, responses and operation ID of mapped routes (`AspNetCore/RequestParameter.cs`, `AspNetCore/OperationIds.cs`) | Y (inferred) | |
| API versioning helpers | **Gap** (delegated to ASP.NET Core) | Y | |
| Dead-letter admin endpoints | **Built**: `MapSinewQuarantine` (list, get, replay, discard) behind a required authorization policy; `sinew quarantine` calls them | Y (`MapDeadLettersEndpoints`) | CAP, NSB dashboards |
| gRPC services from handlers | **Gap**: gRPC is mentioned as an alternative to request/reply, not as a binding | Y (docs mention gRPC; page not read) | |
| SignalR | **Designed** (helpers) | Y (transport) | MT integration |
| DI: Microsoft.Extensions.DependencyInjection / ASP.NET Core | **Built**: `AddSinew`, generated `Add{Name}Module`, scoped dispatcher | Y | MN: also Autofac, SimpleInjector, StructureMap, Ninject. Sinew supports MS DI only |
| Other DI containers | **Gap** (MS DI only; not designed) | - | MN Y |
| ILogger logging | **Built**: `LoggerMessage` classes (`Infrastructure/Log.cs`, `Consumer/ConsumerLog.cs`, `Outbox/RelayLog.cs`, `AspNetCore/Log.cs`) | Y | |
| OpenTelemetry traces | **Built** for dispatch: `ActivitySource "Sinew"` (`SinewTelemetry.cs`). Messaging spans: **Gap in src** (no `StartActivity` in `Sinew.Messaging`) | Y | CAP, Br, MT Y |
| Metrics | **Built**: `sinew.dispatch.duration`; messaging counters (`MessagingTelemetry.cs`). Many documented instruments are not emitted (`stages.md`) | Y | |
| Health checks | **Designed** (`guide/observability.md`) | Y (agents) | |
| Metrics dashboard / monitoring UI | **Gap**: no UI designed beyond admin endpoints | commercial add-on | CAP, MT, NSB (ServicePulse) |
| Admission control, adaptive concurrency | **Designed** (`design/admission-control.md`); only deadline verdict found built | - | MT concurrency limit, rate limiter, kill switch |
| Rate limiting in pipeline | **Designed** (uses `System.Threading.RateLimiting`) | ? | MT rate limiter |
| Kill switch | **Gap** | - | MT Y |
| Multi-tenancy: tenant on caller / envelope | **Built**: `ICallerContext.Tenant`, `EnvelopeHeader.Tenant`, outbox/saga keys include tenant | Y | |
| Multi-tenancy: DB per tenant, catalog, transports per tenant | **Designed** (`design/multi-tenancy.md`) | Y (Marten; RabbitMQ, ASB per tenant) | |
| Tenant-scoped invocation | **Designed** (`ForTenant(...)`) | Y (`InvokeForTenantAsync`) | |
| CLI: describe config | **Built**: `sinew explain`, `sinew manifest`, `sinew manifest check` (`Sinew.Tool/SinewCli.cs`), `sinew topology` for a file the service writes | Y (`describe`, `describe-routing`, `describe-handlers`, `capabilities`, `check-env`, `resources`, `storage`) | |
| CLI: env check | **Built**: `sinew environment check` (SDK, runtimes, one Sinew version). No check of a broker or a database | Y (`check-env`) | |
| CLI: resource setup, storage admin | **Designed** (`diagnostics.md`: store commands) | Y | |
| Reviewed route manifest, breaking-change gate | **Built**: `RouteManifest`, `ManifestDiff`, `manifest check` | - | |
| Analyzers | **Built**: SNW0201 (blocking on async) and SNW0601 (personal data without `[Encrypted]`) + code fixes; other rules **Designed** (`reference/analyzers.md`) | - | |
| Serverless hosting | **Designed**, deferred | - | |
| Aspire integration | **Designed** (`Sinew.Aspire`) | - | |
| MCP / AI agent tools | **Designed** (`Sinew.AI`) | LLM callouts exist (`LlmCallout`, seen on the AOT page; scope not read) | |

### Testing

| Feature | Sinew | Wo | Others |
|---|---|---|---|
| In-process test host | **Built**: `TestHost` | Y (`TrackActivity`, `InvokeMessageAndWaitAsync`) | MT harness Y |
| Fake dispatcher with strict mode | **Built**: `FakeDispatcher` | Y (`TestMessageContext`) | |
| Sent / published capture | **Built**: `MessageLog` | Y (`Sent`, `Executed`, `Scheduled`) | |
| Test caller / tenant | **Built**: `TestCaller` | - | |
| Consumer host in the test host, several services on one in-memory broker, wait for a message to be settled | **Built**: `StartHostedServicesAsync`, `UseSharedInMemoryTransport`, `WaitForSettlementAsync` | Y | MT harness Y |
| Track all downstream activity until idle | **Designed** (`ExecuteAndWaitAsync`) | Y | |
| Controlled time | **Partly built**: `TimeProvider` injected in dispatcher and messaging; test helper **Designed** | Y (`PlayScheduledMessagesAsync`) | |
| Stub external transports | **Designed** (`StubTransport`) | Y | |
| Adapter conformance kit | **Built** (store, transport) | - | |
| Deterministic simulation | **Designed** (`guide/testing.md`) | - | |

### Extra rows requested

| Feature | Sinew | Competitors |
|---|---|---|
| Real-time stream processing (windowing, stateful operators, Kafka / Event Hubs ingestion) | **Gap by scope**. `StreamAsync` is in-process only (built). A Kafka and Event Hubs transport is **Designed** for messaging, not a stream processor. No windowing or stateful stream operators designed | None of the studied tools offers windowing. Wolverine has Marten event subscriptions only. Treat as out of scope unless the product owner says otherwise |
| Stateful integrations and durable workflows beyond sagas | **Designed** via Durable Task / Temporal / Dapr packages, none built | MT state machines and routing slips; NSB sagas; Wolverine sagas |
| CQRS + streaming + batch under one tooling | CQRS **Built** (commands/queries split); streaming **Built** in-process; batch **Designed** only. One pipeline for all three exists only for the first two | Wolverine: handlers, streaming, batching all in one model |
| Event sourcing | **Gap by choice** | Wolverine + Marten |

## Gaps: not designed

Ordered by importance for a decision maker.

1. **Native transports for Redis, NATS, Pulsar.** Wolverine and CAP cover them. Sinew reaches NATS and Redis only through Dapr. Confidence high (grep of design docs).
2. **MySQL, Oracle and RavenDB stores.** Wolverine lists them. SQLite, SQL Server, EF Core are designed, so the common SQL cases are covered by design.
3. ~~**Handler lifetime configuration**~~ Built (roadmap 1.2): `[HandlerLifetime]`. Not built: an assembly-wide default, which the other libraries offer.
4. **Custom notification publisher** and other extension points that MediatR and Mediator have. The shim rejects them.
5. **Custom routing conventions and route sources** (Wolverine `IMessageRoutingConvention`, passthrough sources). Sinew routing is pattern-based only.
6. **Message type forwarding / contract rename aliases.** Wire versions are designed; aliasing an old wire name to a new type was not found.
7. **Resequencer saga** and **scatter-gather** helpers. Wolverine documents both.
8. **State machine sagas and routing slips.** MassTransit only. Probably out of scope; record the decision.
9. **Sticky handlers and multiple handlers per command.** Deliberately excluded by SNW0002; record as non-goal in `choosing.md`.
10. **gRPC binding.** Not designed as a route binding.
11. **Monitoring UI.** CAP, MassTransit and NSB have dashboards; Sinew has CLI and admin endpoints only.
12. **Kill switch** (stop consuming after failure ratio). MassTransit only; adaptive concurrency in the admission design covers part of the intent.
13. **Other DI containers** (Autofac etc.). Mediator.Net supports them. Source-generated registration depends on MS DI.
14. **Event sourcing integration.** Out of scope by decision.
15. **Real-time stream processing with windowing.** Out of scope; none of the studied tools has it.
16. **Broker-neutral request/reply stubbing** (`StubWolverineMessageHandling`). Test host design has `StubTransport` but not per-type reply stubs.

## Gaps: designed, not built

Ordered by importance. "Built" evidence for the neighbouring pieces is in the matrix.

1. **Dispatcher-to-outbox integration** (`PublishAsync`/`SendAsync` staging, `[Message]` routes, unit of work). Without it the outbox is a library, not a framework feature. Every messaging competitor has it integrated.
2. **Real transports.** In-memory, Azure Service Bus, Azure Storage Queues and RabbitMQ exist. Kafka and SQS are the next expected by users.
3. **Consumer host** (hosted service that wires transport, inbox, handlers, settlement). `MessageConsumer` is a sink only. Batching, partitioning and local queues depend on it.
4. **Error policy engine, circuit breaker.** Quarantine with operator replay is built (`QuarantineService`, `MapSinewQuarantine`, `sinew quarantine`).
5. **Scheduling API and recurring messages.** Store and saga timeouts exist; user-facing `ScheduleAsync`, cancel, and cron do not.
6. **Handler-level idempotency** (`[Idempotent]`). The inbox dedupe, `IdempotentExecutor` and `WithIdempotency` on HTTP routes are built.
7. **Partitioned sequential messaging.** Wolverine has it since v5. Named work item.
8. ~~**Batch handlers.**~~ Built: size and time triggers and failure isolation.
9. ~~**Message-body encryption.**~~ Built.
10. **Durable local queues.** Wolverine's local queues are a main selling point for the in-process case.
11. **Additional stores** (SQL Server, DynamoDB).
12. **Observability completion**: messaging spans, health checks, the metrics page's unemitted instruments.
13. **Multi-tenancy runtime** (catalog, per-tenant stores and transports, `ForTenant`).
14. **Admission control and rate limiting** beyond the deadline check; HTTP 429 mapping.
15. **CLI**: resource setup. The quarantine commands, `topology` and an environment check are built. Wolverine's `describe`, `check-env`, `resources` set the expectation.
16. **Workflow packages** (Durable Task, Temporal, Dapr Workflow).
17. **Test kit**: `ExecuteAndWaitAsync`, `StubTransport`, controlled time helpers.
18. **`MapStream` (SSE)** in `Sinew.AspNetCore`.
19. **Analyzers** SNW0101-SNW0501 other than SNW0201.
20. **Other codecs** (Protobuf, MessagePack, Avro), `Sinew.AI`, Aspire, serverless.

## Where Sinew goes beyond

Only items verified in `src/` or by comparison with what the competitor docs describe. "Beyond" means the competitor docs read do not show an equivalent; this is not proof that none exists.

- **Per-route access gate with caller kinds and resource authorizers** at dispatch (`[Access]`, `Gate`, `IResourceAuthorizer<T>`). No studied competitor documents an equivalent.
- **Route manifest with a CI diff gate** (`RouteManifest`, `ManifestDiff`, `sinew manifest check`). Verified in the CLI source and the sample check in CI.
- **Allocation-free dispatch path measured against MediatR** (73 ns, none allocated, vs 584 B for MediatR with two behaviors; one machine, `stages.md`). Comparison runs against Mediator and DispatchR are not published; the benchmark project contains their message types but no result was verified here.
- **Full Native AOT for the core packages**, including the generator-based route table. Wolverine documents AOT as partial; Mediator also supports it.
- **Compile-time diagnostics for handler wiring** and a blocking-on-async analyzer with code fix. Mediator warns on missing handlers; none of the others documents the blocking analyzer.
- **Fencing tokens on outbox relay claims** and generation checks on saga timeouts (`OutboxRelay`, `SagaTimeout.Generation`). Wolverine docs describe leader election and stale recovery but not fencing; this is an observation about the docs read, not a correctness comparison.
- **Payload-hash conflict detection on the inbox** (`PayloadHash`, `RejectReason.IdConflict`): a reused message ID with a different payload is rejected rather than treated as a duplicate.
- **Store and transport conformance kits shipped as packages** (`Sinew.Testing.Conformance`). Wolverine recommends transport tests for authors; no packaged store kit was found in the pages read.
- **Expected-failure results as values** (`TrySendAsync`) next to throwing `SendAsync`, with HTTP mapping to ProblemDetails.
- **MediatR source-compat shim** with documented gaps (`Sinew.Compat.MediatR`).

Not claimed: any speed advantage over Mediator or DispatchR, any production maturity, and any feature in the "Designed" lists.

## Method notes and uncertainty

- Wolverine pages returned 404 for sagas, scheduling, multi-tenancy, encryption and message-expiration at the first URLs tried; equivalents were read at other paths, except encryption, which was not read. Wolverine rate limiting and health checks beyond agents were not confirmed.
- MassTransit pages were read through a redirect to `masstransit.massient.com`; the pages gave no licence terms.
- Mediator.Net's licence is stated two ways on its README.
- Rebus, Brighter, CAP and NServiceBus were read from README or overview pages only. Their `-` and "not on page read" cells mean unknown, not absent.
- MediatR 13 behaviour (publisher strategies, licence tiers) was not confirmed from its own pages; the wiki read described 12.x features and licence-key handling.
