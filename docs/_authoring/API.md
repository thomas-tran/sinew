# Canonical public API (authoring reference)

Names and shapes every page must use. Namespaces: `Sinew` (core), `Sinew.Messaging`, `Sinew.AspNetCore`, `Sinew.Testing`. All async APIs take `CancellationToken ct` last and return `ValueTask` / `ValueTask<T>` unless shown otherwise.

## Messages (`Sinew.Abstractions`, targets net10.0; net11.0; netstandard2.0)

```csharp
public interface IMessage { }
public interface ICommand : IMessage { }                       // no result
public interface ICommand<TResult> : IMessage { }
public interface IQuery<TResult> : IMessage { }
public interface IEvent : IMessage { }                         // in-process only
public interface IIntegrationEvent : IEvent { }                // crosses process boundary via outbox
public interface IStreamQuery<TItem> : IMessage { }
```

Message attributes:

| Attribute | Meaning |
|---|---|
| `[Message("orders.order-placed", Version = 1)]` | Stable wire name and version. Required for integration events and remote commands |
| `[OrderingKey]` (on a property; use `[property: OrderingKey]` in records) | Per-key ordering |
| `[Topic("pricing.{Region}.{Category}")]` | Topic template |
| `[Delivery(DeliveryMode.Durable \| DeliveryMode.BestEffort)]` | Delivery mode; integration events default to `Durable` |
| `[Expires(Seconds = 300)]` | Message expiry; expired → quarantine |
| `[Encrypted]` | Payload encryption for every registration of the type (built; `encrypt: true` on `AddContract` does the same for one registration, see [ADR M6](../adr/M6-message-encryption.md)) |
| `[PersonalData]` (on a property) | A label that SNW0601 checks (built). Redaction is not built |
| `[Access(Policy = "Orders.Place", Callers = CallerKinds.User \| CallerKinds.Agent)]` | Access policy; `Callers` default `User \| Service \| Workload` (Agent, Device and System opt in; transport-consumed routes need `Workload`) |
| `[Transactional]` | Run in a unit of work |
| `[Idempotent]` (commands) / `[Idempotent(Window = "24:00:00")]` | API idempotency receipts (not built; `.WithIdempotency()` on the route is, see [ADR M5](../adr/M5-scheduling-and-idempotency.md)) |
| `[Dedupe(DedupeStrategy.Inbox \| OffsetCheckpoint \| HandlerIsIdempotent)]`, `[Dedupe(Key = nameof(X.EventId))]` | Consumer dedupe strategy / business key (not built; `SubscriptionOptions.Dedupe` is, see [ADR M13](../adr/M13-batch-processing-and-ordered-consumption.md)) |
| `[Admission(Priority.Critical \| High \| Normal \| BestEffort)]` | Admission priority |
| `[RateLimit("per-user", PermitsPerSecond = 5)]` | Admission rate limit |
| `[Timeout(Seconds = 30)]` | Handler timeout |
| `[PublishStrategy(PublishStrategy.Sequential \| Parallel)]` | Local event publish strategy |
| `[HandlerLifetime(HandlerLifetime.Singleton \| Scoped \| Transient)]` | Lifetime the generated module registers a handler class with; default `Scoped` |

## Handlers

```csharp
public interface ICommandHandler<TCommand> where TCommand : ICommand
{ ValueTask HandleAsync(TCommand command, CancellationToken ct); }
public interface ICommandHandler<TCommand, TResult> where TCommand : ICommand<TResult>
{ ValueTask<TResult> HandleAsync(TCommand command, CancellationToken ct); }
public interface IQueryHandler<TQuery, TResult> where TQuery : IQuery<TResult>
{ ValueTask<TResult> HandleAsync(TQuery query, CancellationToken ct); }
public interface IEventHandler<TEvent> where TEvent : IEvent
{ ValueTask HandleAsync(TEvent evt, CancellationToken ct); }
public interface IStreamQueryHandler<TQuery, TItem> where TQuery : IStreamQuery<TItem>
{ IAsyncEnumerable<TItem> HandleAsync(TQuery query, CancellationToken ct); }
public interface IBatchHandler<T> where T : notnull   // Sinew.Messaging
{ ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct); }
```

Handler attributes: `[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]`, `[Subscribe("pricing.au.*")]`, `[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16, Mode = LocalQueueMode.Durable)]`, `[Retry(3)]`, `[Timeout(...)]`, `[Use(typeof(FraudCheck<,>))]`.

Pure handler option: implement `IPureCommandHandler<TCommand, TResult>` (where `TCommand : ICommand<TResult>`) whose `HandleAsync` returns `ValueTask<Handled<TResult>>`; `Handled.Empty` for commands without a result. Do NOT write `ICommandHandler<PlaceOrder, Handled<OrderReceipt>>` (violates the constraint):
```csharp
return Handled.With(new OrderReceipt(order.Id)).Publish(new OrderPlaced(...)).Send(new AuthorizePayment(...));
```

`IMessageContext` (injectable in consumers and handlers): `MessageId` (string, a UUIDv7 text by default, up to 128 characters), `CorrelationId` (string), `CausationId` (string), `BusinessKey`, `Tenant` (string?), `Attempt` (int), `IdempotencyKey` (string, stable across attempts: derived from message ID + handler), `Headers` (IReadOnlyDictionary<string,string>), `ReceivedAt`, `Transport` (string?).

## Dispatcher

```csharp
public interface IDispatcher
{
    ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default);
    ValueTask SendAsync(ICommand command, CancellationToken ct = default);
    ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default);
    ValueTask<object?> SendAsync(object message, CancellationToken ct = default);
    ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default);
    ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default) where TEvent : IEvent;
    ValueTask PublishAsync<TEvent>(TEvent evt, Action<PublishOptions> configure, CancellationToken ct = default) where TEvent : IEvent;
    ValueTask PublishToTopicAsync<TEvent>(string topic, TEvent evt, CancellationToken ct = default) where TEvent : IIntegrationEvent;
    ValueTask BroadcastToInstancesAsync<TEvent>(TEvent evt, CancellationToken ct = default) where TEvent : IEvent;
    IAsyncEnumerable<TItem> StreamAsync<TItem>(IStreamQuery<TItem> query, CancellationToken ct = default);
    ValueTask<ScheduledMessageId> ScheduleAsync<TMessage>(TMessage message, TimeSpan delay, CancellationToken ct = default) where TMessage : IMessage;
    ValueTask<ScheduledMessageId> ScheduleAsync<TMessage>(TMessage message, DateTimeOffset at, CancellationToken ct = default) where TMessage : IMessage;
    ValueTask CancelScheduledAsync(ScheduledMessageId id, CancellationToken ct = default);
    ValueTask<TReply> RequestAsync<TReply>(ICommand<TReply> command, TimeSpan timeout, CancellationToken ct = default);
    IDispatcher AsSystem(string reason);
    IDispatcher ForTenant(string tenantId);        // System callers only; audited
}
```

`PublishOptions`: `OrderingKey`, `Topic`, `ExpiresIn`, `Headers`, `DeliverAt`. `DispatchResult<T>`: `IsSuccess`, `Value`, `Failure` (`FailureKind.Shed | Denied | Invalid | NotFound | Conflict | Error`), `Problem` (ProblemDetails-compatible).

## Middleware

```csharp
public readonly struct Next<TMessage, TResult> { public ValueTask<TResult> InvokeAsync(TMessage message, CancellationToken ct); } // zero-allocation continuation; behaviors call next.InvokeAsync(message, ct). Stream behaviors keep a Func delegate.
public interface IBehavior<TMessage, TResult>
{ ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct); }
public interface IBeforeHandler<TMessage>
{ ValueTask<HookResult> BeforeAsync(TMessage message, CancellationToken ct); }
public interface IAfterHandler<TMessage, TResult>
{ ValueTask AfterAsync(TMessage message, TResult result, CancellationToken ct); }
public interface IAfterCommit<TMessage, TResult>
{ ValueTask AfterCommitAsync(TMessage message, TResult result, CancellationToken ct); }
public interface IFinallyHandler<TMessage>
{ ValueTask FinallyAsync(TMessage message, Exception? exception, CancellationToken ct); }
public interface IExceptionHandler<TMessage, TResult, TException> where TException : Exception
{ ValueTask<ExceptionHandling<TResult>> HandleAsync(TMessage message, TException exception, CancellationToken ct); }
// ExceptionHandling<T>.Handled(result) | ExceptionHandling<T>.Rethrow
public interface IExceptionAction<TMessage, TException> where TException : Exception
{ ValueTask ExecuteAsync(TMessage message, TException exception, CancellationToken ct); }
public interface IStreamBehavior<TQuery, TItem>
{ IAsyncEnumerable<TItem> HandleAsync(TQuery query, Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next, CancellationToken ct); }
public interface IEventPublisher   // custom local publish strategy
{ ValueTask PublishAsync(IReadOnlyList<EventHandlerExecutor> handlers, IEvent evt, CancellationToken ct); }
public interface IResourceAuthorizer<TMessage>
{ ValueTask<AuthorizationOutcome> AuthorizeAsync(TMessage message, ICallerContext caller, CancellationToken ct); }
```

`HookResult`: `Continue`, `Stop(object? result)`, `NotFound(string detail)`, `Invalid(string detail)` / `Invalid(IDictionary<string,string[]> errors)`, `Forbidden(string detail)`.

Registration: `o.Behaviors.Add(typeof(Timing<,>), order: 100)`; `[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "Shop.Orders.*", Order = 200)]`; `[Use(typeof(...))]`. Hooks and exception handlers are discovered by the generator (no registration).

Validation: `IValidator<TMessage>` with `ValueTask<ValidationResult> ValidateAsync(TMessage message, CancellationToken ct)`; DataAnnotations attributes are validated by the opt-in `Sinew.Validation` package: derive `AttributeValidator<TMessage>` (constructor takes `AttributeValidationEngine`), mark the message `[ValidatableType]` and call `AddValidation()` and `AddSinewAttributeValidation()`.

Route manifest: `IRouteManifest` (resolved from DI) has `Routes` (`IReadOnlyList<RouteDescriptor>`, each with a `Pipeline` list of stage names) and `ToJson()`. The CLI is `sinew manifest`, `sinew manifest check --baseline <file> [--fail-on widening,narrowing,changed|any]` and `sinew explain <message>`. The generator also emits one `[assembly: SinewRoute(...)]` attribute per route (not for user code).

Messaging topology: `MessagingTopology` (resolved from DI, registered by `AddSinewMessaging`) has `ToJson()`. A transport may implement `ITransportTopology` (`DescribeSender(SenderDescriptor)`, `DescribeReceiver(SubscriptionDescriptor)`, both returning `IReadOnlyList<EntityAccess>`; `EntityAccess(EntityRight Right, string Kind, string Entity)`; `EntityRight.Send | Receive`). The CLI is `sinew topology <file>`, `sinew topology check <file> --baseline <file>` and `sinew environment check [<target>...] [--configuration] [--framework]`.

## Caller identity

`ICallerContext`: `Kind` (`CallerKind.User | Service | Workload | System | Agent | Device`), `UserId`, `ServiceId`, `Tenant`, `Deadline` (DateTimeOffset?), `ActingFor` (for agents), `Claims`. `CallerContext.System("job-name")`; `CreateSystemScope("job-name")` on `IServiceScopeFactory` and `IServiceProvider` returns an `AsyncServiceScope` with that caller and logs event 3 to `Sinew.Audit`. `CallerKinds` flags enum for `[Access(Callers = ...)]`.

`app.UseSinewCaller()` (`Sinew.AspNetCore`) gives every endpoint that Sinew did not map (controllers, Razor Pages, hand-written handlers) the caller a mapped route has. No caller for an unauthenticated request. Not for SignalR hub methods.

## Sagas

```csharp
public abstract class SagaState { public Guid Id { get; set; } public int Version { get; set; } }
public abstract class Saga<TState> where TState : SagaState, new()
{
    protected TState State { get; }
    protected void Send<T>(T command) where T : IMessage;
    protected void Publish<T>(T evt) where T : IEvent;
    protected void Reply<T>(T reply) where T : IMessage;
    protected void Schedule<T>(T message, TimeSpan delay) where T : IMessage;
    protected void Complete();
    protected void Complete<T>(T finalEvent) where T : IEvent;
}
[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00")]   // optional StartedBy = typeof(OrderPlaced); default: the first message type with a Handle method that can create state
// handler methods: public void Handle(TMessage m); optional public void OnTimeout(); optional static void NotFound(TMessage m) or NotFound(TMessage m, SagaNotFoundContext ctx), where ctx.Send/ctx.Publish stage compensating messages; [Saga(Retention = "7.00:00:00")] sets tombstone retention
```

## Built today for `PublishAsync` to the outbox (`Sinew.Messaging`, stage 0.1)

The design shapes below are not all built. What exists: `IIntegrationEvent`, `[Message(name, Version = n)]`, `services.AddSinewMessaging(Action<SinewMessagingBuilder>)`, `SinewMessagingBuilder` (`Services`, `Shards`, `ServiceName`, `UseInMemoryStore()`, `AddContract<T>(JsonTypeInfo<T>, destination, orderingKey)`, `ConfigureRelay`, with `RelayOptions.UnreadableRows` = `UnreadableRowPolicy.Block` (default) or `Quarantine`), `StoreTransactionAccessor` (`Current`, `Use(IStoreTransaction)`), `UseInMemoryTransport()`, `UseAzureStorageQueues(connectionString | Func<IServiceProvider, QueueClientOptions, QueueServiceClient>, configure, name)` (package `Sinew.Transport.AzureStorageQueues`, [ADR M7](../adr/M7-azure-storage-queues.md)), `UseKeyVaultKeyProvider(Uri keyEncryptionKeyId, IConfiguration wrappedKeys, Action<KeyVaultKeyProviderOptions>? configure)` (package `Sinew.Messaging.KeyVault`, [ADR M9](../adr/M9-azure-key-vault-key-provider.md)), `UseClaimCheck(Func<IServiceProvider, IClaimCheckStore>, Action<ClaimCheckOptions>?)` and `MaxPayloadBytes`, `UseAzureBlobClaimCheck(Uri | Func<IServiceProvider, BlobContainerClient>, ...)` (package `Sinew.ClaimCheck.AzureBlob`, [ADR M19](../adr/M19-claim-check.md)), `UseAzureContainerApps(Action<AzureContainerAppsOptions>?)` with `MapSinewProbes(int? port)` and `AddSinewAzureMonitor(Action<AzureMonitorExporterOptions>?)` ([ADR M22](../adr/M22-azure-hosting-packages.md)), `UsePostgreSql(NpgsqlDataSource | Func<IServiceProvider, NpgsqlDataSource>, configure)`. Decisions: [ADR M1](../adr/M1-dispatcher-to-outbox.md). Also built, [ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md) (Accepted): `IDirectPublisher.PublishAsync<T>(T, StageOptions?, CancellationToken)` and `SinewMessagingBuilder.PublishDirect(destination)` (send without the outbox), `SinewMessagingBuilder.ConfigureTraceContext(Action<TraceContextOptions>)` with `TraceContextOptions.TraceParentProperty` and `TraceStateProperty`, and, in `Sinew.AspNetCore`, `AddSinewEntraAppOnly(Action<EntraAppOnlyOptions>)` with `EntraAppOnlyOptions.AllowedApplications` and `ReportOnly`.

## Configuration (code)

The block below is the designed form. `o.UsePostgreSql(connectionStringName: ...)` and the other `o.` calls are not built; use `AddSinewMessaging` as above.

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Orders");          // or UseSqlServer, UseCosmosDb, UseDynamoDb, UseMongoDb, UseSqlite, UseEntityFrameworkCore<TDbContext>()
    o.AddTransport("events", t => t.UseKafka("Kafka"));        // UseAzureServiceBus, UseRabbitMq, UseAmazonSqs, UseGooglePubSub, UseEventHubs, UseMqtt, UseDapr, UsePostgreSqlQueue, UseSqlServerQueue, UseInMemory
    o.Route("orders.*").To("events");                           // .Sharded(16), .Ordered()
    o.Topics.Allow("pricing.{region}.*");
    o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);         // ByTenant(), ByProperty("OrderId", "Id")
    o.Errors.For<AuthorizePayment>().On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter());
    o.Errors.Listener("payments").CircuitBreaker(failureRatio: 0.5, minimumThroughput: 50, breakFor: TimeSpan.FromMinutes(1));
    o.Recurring<RebuildBestSellers>("0 */15 * * * *", overlap: Overlap.Skip, missed: Missed.RunOnce);
    o.Tenancy(t => { t.ResolveFrom(TenantSource.Claim("tid")); t.Catalog<SqlTenantCatalog>(); t.Default(TenancyModel.Shared, Isolation.RowLevelSecurity); });
    o.Propagate.Headers("x-channel");
    o.ScaleTier = ScaleTier.T2;
});
```

Error actions: `RetryInline(n)`, `Requeue()` (not on ordered routes), `RetryWithCooldown(params TimeSpan[])`, `ThenSchedule(n, Backoff)`, `PauseListener(TimeSpan)`, `Quarantine()`, `Discard()`, `PublishFault()`, `Custom<TAction>()`, `OnExhausted()`. Poison policy for ordered routes: `OnPoison.ParkKey` (default) / `OnPoison.SkipAndContinue` via `o.Route(...).OnPoison(...)`.

## Configuration (appsettings)

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": { "orders.*": "events", "payments.*": "commands" },
    "ScaleTier": "T2",
    "Relay": { "Mode": "Signal", "BatchSize": 100 },
    "Dedupe": { "Default": "Inbox", "RetentionDays": 7 },
    "Idempotency": { "DefaultWindow": "24:00:00" },
    "Admission": { "Enabled": true },
    "Telemetry": { "SampleRatio": 0.1 }
  }
}
```

Provider names: Store `SqlServer | PostgreSql | EntityFrameworkCore | CosmosDb | DynamoDb | MongoDb | Sqlite | InMemory`. Transport `AzureServiceBus | EventHubs | RabbitMq | Kafka | AmazonSqs | GooglePubSub | Mqtt | Dapr | PostgreSqlQueue | SqlServerQueue | InMemory | DurableLocal`. Relay modes `Signal | Cdc`. Scale tiers `T1..T4`.

## Bindings

```csharp
app.MapCommand<PlaceOrder>("/orders");                 // POST; 200 + result, 204 for ICommand, 202 for remote commands (staged), ProblemDetails on failure
app.MapQuery<GetProduct>("/products/{sku}");           // GET; route + query binding
app.MapStream<AskShoppingAssistant>("/assistant");     // Server-Sent Events
app.MapMcpTools(tools => tools.Add<GetOrderStatus>("get_order_status", "Look up ..."));
```

## SPI (for transport and store authors)

```csharp
public interface ITransport : IAsyncDisposable
{
    string Name { get; }
    TransportCapabilities Capabilities { get; }
    ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct);
    ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct);
    ValueTask ProvisionAsync(TopologyPlan plan, CancellationToken ct);   // development only
}
public interface ITransportSender { ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct); }
public interface IReceiver : IAsyncDisposable { ValueTask StartAsync(CancellationToken ct); ValueTask StopAsync(DrainOptions drain, CancellationToken ct); }
public interface IMessageSink { ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct); }
public interface IReceivedMessage { ValueTask CompleteAsync(CancellationToken ct); ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct); ValueTask RejectAsync(string reason, CancellationToken ct); ValueTask RenewLeaseAsync(CancellationToken ct);
    ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct); /* default: maps to the three calls; override to record Description and Properties */ }
public sealed record TransportCapabilities(
    SettlementModel Settlement, OrderingModel Ordering, bool NativeDeduplication, TimeSpan? DeduplicationWindow,
    bool NativeDelayedDelivery, TimeSpan? MaxDelay, bool NativeDeadLetter, bool LeaseRenewal,
    int MaxMessageBytes, bool BrokerSideFiltering, bool PerKeyOrderingAcrossConsumers);
```

Consumer host subscriptions on `SinewMessagingBuilder`: `Subscribe(destination, consumer, configure)`, `SubscribeBatch<T>(destination, consumer, configureBatch, configure)` and `SubscribeSagas(destination, consumer, sagas => sagas.Add(definition).Add(services => definition).Configure(options), configure)`. `UseHost(host => host.RunRecurring = true)` also runs the schedules registered with `Recurring<T>(name, schedule, message, missed)`.

Optional store transaction interfaces, tested with `is`: `IScopedStoreTransaction` (the DI scope a handler of the consumer host runs in; EF Core store with `UseEntityFrameworkCore<TContext>(store => store.ShareContextWithHandlers = true)`), `IReceiptTransaction`, `IRecurringTransaction`, `IQuarantineTransaction` (add, list, get, resolve); the in-memory, PostgreSQL and EF Core stores implement these three.

Optional store interfaces, tested with `is`: `IRetentionStore`, `IOutboxBacklogStore`, `IOutboxQuarantineStore` (`QuarantineOutboxAsync(row, fence, entry, ct)` returning whether the claim still held, `ReleaseQuarantinedOutboxAsync(quarantineId, message, releasedBy, ct)` returning `OutboxReleaseOutcome` `Released | NotActive | MessageIdInUse`). `ReplayOutcome`: `Handled | StillFailing | NotFound | NotActive | UnknownConsumer | Unreadable | Released | AlreadyInOutbox`.

Store SPI: `IMessageStore`, `IDedupeStore`, `IIdempotencyStore`, `ISagaStore`, `IQuarantineStore`, `IUnitOfWork` (see architecture doc 7.6), `ITenantCatalog`, `ILeaseStore` (`TryAcquireAsync(resource, owner, ttl)` returning `Lease` with `FencingToken` long; `RenewAsync`, `ReleaseAsync`).

## Testing

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
await host.StartHostedServicesAsync();                 // built: the relay and receivers of UseHost()
await broker.WaitForSettlementAsync(m => m.Source == "orders", timeout);  // built, on InMemoryTransport; share one with UseSharedInMemoryTransport(broker)
await host.ExecuteAndWaitAsync(() => host.SendAsync(new PlaceOrder(cartId, shipTo)));
host.Published<OrderPlaced>(); host.Sent<ReleaseStock>(); host.Scheduled<SendCartReminder>(); host.Quarantined();
await host.DeliverAsync(new StockReserved(orderId));
host.Time.Advance(TimeSpan.FromHours(1));
host.StubTransport("payments");
var fake = new FakeDispatcher();  // fake.Sent, fake.Published, fake.Scheduled
TestCaller.User(id), TestCaller.Agent(agentId, actingFor: userId), TestCaller.System("job"), TestCaller.Tenant("seller-42")
```

## CLI (`dotnet sinew`)

`manifest` (write manifest JSON), `diff --base <file>` (access widening and schema compatibility; non-zero exit on violations), `topology --format bicep|terraform`, `explain <MessageType>` (route, pipeline order, ordering key, topic, transport capabilities), `quarantine list|replay|discard`, `schedule list|cancel`, `store migrate|script`.

## Analyzer IDs

SNW0001 no handler; SNW0002 multiple handlers for command/query; SNW0003 broadcast message type with no handler; SNW0018 more than one batch handler for a contract (built); SNW0101 route bound to HTTP, gRPC or MCP without `[Access]` (transport-consumed routes without `[Access]` get implicit Workload-only access); SNW0102 no stable `[Message]` name; SNW0103 access widened; SNW0104 breaking schema change; SNW0201 blocking on async; SNW0202 integration event outside transactional route; SNW0204 HttpClient call without idempotency key on durable route; SNW0301 more than one `[OrderingKey]`; SNW0302 order-breaking error action on ordered route; SNW0303 topic literal matches no declared pattern; SNW0401 saga handler async or does I/O; SNW0402 saga message without correlation property; SNW0403 after-commit hook writes through unit of work; SNW0501 cross-module internal call; SNW0601 personal data without `[Encrypted]` on transport route.

## Running scenario messages

`GetProduct(string Sku) : IQuery<ProductDto>`, `AddToCart`, `GetCart`, `PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>`, `CancelOrder(Guid OrderId) : ICommand`, `OrderPlaced(Guid OrderId, Guid CustomerId, IReadOnlyList<OrderLine> Lines, decimal Total)` (`orders.order-placed`, key OrderId), `OrderConfirmed`, `OrderCancelled(Guid OrderId, string Reason)`, `OrderShipped`, `ReserveStock` (handler of OrderPlaced in Inventory), `StockReserved`, `StockReservationFailed(Guid OrderId, string Sku)`, `ReleaseStock`, `StockReleased`, `StockChanged(string Sku, int Available)` (key Sku), `AuthorizePayment(Guid OrderId, decimal Amount)` (Service Bus queue `payments`, set with `.Destination("payments")`; default naming would be `payments-commands`), `VoidPayment`, `PaymentAuthorized`, `PaymentDeclined`, `PriceChanged(string Sku, string Region, string Category, decimal Price)`, `ProductViewed` (best effort), `SendCartReminder(Guid CartId)`, `RebuildBestSellers`, `GetRecommendations`, `GetOrderStatus(Guid OrderId)` (agent tool), `AskShoppingAssistant(string Question) : IStreamQuery<string>`, `InvalidatePriceCache(string Sku)`, `PaymentWebhook(string EventId, ...)`. Saga: `CheckoutSaga : Saga<CheckoutState>` (see architecture 6.6).
