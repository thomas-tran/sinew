# Migrating from Wolverine, MassTransit or NServiceBus

This page is for teams that already run a .NET messaging framework. It maps Wolverine concepts to Sinew, shows how to run both side by side through a bridge adapter while flows move one at a time, and covers MassTransit and NServiceBus, including the interop envelope mappers that let services exchange messages during a migration.

::: info Status
Sinew is a proposed design. Wolverine, MassTransit and NServiceBus code on this page is illustrative and written from their public documentation; check their docs for exact signatures in the version you run.
:::

## Before you start

**Be clear about why you are moving.** Wolverine is MIT-licensed and mature; the case for Sinew over it is governance (access policy, caller identity, a reviewed manifest), Native AOT for the verified packages, broker portability with identical guarantees, and the hyperscale profile, not cost. For MassTransit (v8 support ends 31 December 2026; v9 is commercial) and NServiceBus (RPL-1.5 or commercial), licence cost is part of the case. If you rely on Marten event sourcing, keep Wolverine for those services. See [choosing Sinew](/introduction/choosing).

**One rule governs every migration:** each flow has exactly one owner of its outbox, dedupe, retries and settlement. A message is never staged by two outboxes or deduplicated by two inboxes. You move ownership flow by flow, and you drain or transfer the backlog before you move a queue.

## From Wolverine

The mental models are close. Both frameworks have handlers for messages, an outbox and inbox in your database, sagas, scheduled messages, local queues and error policies. The main differences are that Sinew uses explicit interfaces instead of naming conventions, generates all code at build time instead of at runtime or through a pre-generation step, and makes routes governed: internal by default, with access, topics and schemas recorded in a manifest.

### Concept mapping

**Dispatching**

| Wolverine | Sinew | Notes |
|---|---|---|
| `IMessageBus` | `IDispatcher` | |
| `bus.InvokeAsync(cmd)` | `SendAsync(cmd, ct)` | In-process |
| `bus.InvokeAsync<T>(cmd)` | `SendAsync<T>(cmd, ct)` | `TrySendAsync` returns a result instead of throwing |
| `bus.InvokeAsync<T>(cmd)` to a remote endpoint | `RequestAsync<TReply>(cmd, timeout, ct)` | Not durable; discouraged; prefer HTTP, gRPC or a saga |
| `bus.SendAsync(msg)` | `SendAsync(remoteCommand, ct)` | A command with a `[Message]` name and no local handler; staged in the outbox |
| `bus.PublishAsync(msg)` | `PublishAsync(evt, ct)` | |
| `bus.EndpointFor("payments").SendAsync(msg)` | No endpoint in feature code; `o.Route("payments.*").To("commands")` | Destinations live in configuration |
| `bus.ScheduleAsync(msg, delay)` | `ScheduleAsync(msg, delay, ct)` | Plus `CancelScheduledAsync` in the same transaction |
| `bus.BroadcastToTopicAsync(topic, msg)` | `PublishToTopicAsync(topic, evt, ct)` | Topic must match a declared pattern |
| Send to every node | `BroadcastToInstancesAsync(evt, ct)` | At most once; every instance must have a handler |
| `bus.InvokeForTenantAsync(tenant, msg)` | `ForTenant(tenant).SendAsync(msg, ct)` | System callers only; audited |
| `DeliveryOptions` | `PublishOptions` (`OrderingKey`, `Topic`, `ExpiresIn`, `Headers`, `DeliverAt`) | |

**Handlers and middleware**

| Wolverine | Sinew | Notes |
|---|---|---|
| Handler discovery by naming convention (`*Handler`, `Handle`, `Consume`) | Explicit interfaces: `ICommandHandler<,>`, `IQueryHandler<,>`, `IEventHandler<>` | Found by the source generator |
| Method injection | Constructor injection | |
| Cascading messages (return values, tuples, `OutgoingMessages`) | Pure handlers returning `Handled<TResult>`, or `IDispatcher` | |
| `Before`, `Load`, `Validate` methods; `HandlerContinuation.Stop` | `IBeforeHandler<TMessage>` returning `HookResult` | Filtered by message type at build time |
| `After` | `IAfterHandler<TMessage, TResult>` | Before commit |
| `AfterCommit` | `IAfterCommit<TMessage, TResult>` | Failures logged, never roll back |
| `Finally` | `IFinallyHandler<TMessage>` | |
| `[Entity]` parameter, 404 when missing | Before hook returning `HookResult.NotFound(...)` | No attribute loaders |
| Middleware policies (`opts.Policies.AddMiddleware<T>()`) | `IBehavior<,>` via `o.Behaviors.Add`, `[assembly: ApplyBehavior]`, `[Use]` | Applied by generic constraint |
| `IMessageContext`, `Envelope` | `IMessageContext` (read-only metadata) and `IDispatcher` | |
| Open-generic handlers | Supported for generic messages whose closed type is written in the project; closed at build time, with limits listed in [generic handlers](/guide/handlers/#generic-handlers) | Not supported in Wolverine |
| Runtime code generation, `codegen write`, `TypeLoadMode.Static` | Source generator at build time | Nothing to pre-generate |

**Messaging**

| Wolverine | Sinew | Notes |
|---|---|---|
| Message partitioning with fixed slots (`PartitionSlots`) | Keyed lanes: one lane per active key | Retries keep the order |
| Sharded and global partitioning | `o.Route(...).Sharded(16)` with leased shards | |
| `MultipleHandlerBehavior.Separated` | Default: each handler is an independent consumer | |
| Local queues (`opts.LocalQueue(...)`, sequential or parallel) | `[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16, Mode = LocalQueueMode.Durable)]` | |
| `Saga` with `Start` and `Handle` methods | `Saga<TState>` with `Handle` methods | Saga handlers are synchronous, no I/O |
| `TimeoutMessage` | `[Saga(Timeout = "00:15:00")]` with `OnTimeout()`, or `Schedule(...)` | |
| `OnException<T>()` error policies | `o.Errors.For<TMessage>().On<TException>()...`, `[Retry(n)]` | See [error policies](#error-policies) |
| Durability modes | See [durability modes](#durability-modes) | |
| Dead letter queues and admin | Quarantine: `dotnet sinew quarantine list\|replay\|discard` | Access-controlled and audited |
| Unknown messages: logged and discarded | Quarantined with reason `UnknownContract` | |

**Operations and testing**

| Wolverine | Sinew |
|---|---|
| `dotnet run -- describe` | `dotnet sinew explain <MessageType>` |
| `dotnet run -- resources setup` | Development auto-provisioning; production topology from `dotnet sinew topology --format bicep\|terraform` |
| `TrackActivity()`, `InvokeMessageAndWaitAsync` | `host.ExecuteAndWaitAsync(...)` |
| `ITrackedSession.Sent.SingleMessage<T>()` | `host.Sent<T>()`, `host.Published<T>()` |
| `StubAllExternalTransports()` | `host.StubTransport("payments")` per transport |
| `TestMessageContext` | `FakeDispatcher` |

### Handlers: conventions to interfaces, cascading to pure handlers

Wolverine finds handlers by name and lets a handler return the messages it wants sent:

```csharp
// Wolverine
public static class PlaceOrderHandler
{
    [Transactional]
    public static async Task<(OrderReceipt, OrderPlaced)> Handle(PlaceOrder cmd, OrdersDb db, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);
        var order = Order.Create(cart, cmd.ShipTo);
        db.Orders.Add(order);
        return (new OrderReceipt(order.Id), new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total));
    }
}

var receipt = await bus.InvokeAsync<OrderReceipt>(cmd, ct);   // first tuple item is the response
```

Sinew has two styles. The default injects `IDispatcher`:

```csharp
public sealed class PlaceOrderHandler(OrdersDb db, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);
        var order = Order.Create(cart, cmd.ShipTo);
        db.Orders.Add(order);
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}
```

The optional pure style is the closest to cascading messages. The returned messages are staged exactly as `PublishAsync` and `SendAsync` stage them, and tests need no mocks:

```csharp
public sealed class PlaceOrderHandler(OrdersDb db) : IPureCommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<Handled<OrderReceipt>> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);
        var order = Order.Create(cart, cmd.ShipTo);
        db.Orders.Add(order);
        return Handled.With(new OrderReceipt(order.Id))
            .Publish(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total));
    }
}
```

The caller still receives an `OrderReceipt` from `SendAsync`; the generator unwraps `Handled<TResult>`. Whether pure handlers stay as a second style is an open design decision, so prefer the `IDispatcher` style for new code unless your team already relies on cascading.

### Middleware conventions to hooks

Wolverine middleware is discovered by method name (`Before`, `Load`, `Validate`, `After`, `Finally`) and is not filtered by message type. Sinew hooks are typed interfaces, discovered by the generator, applied only to the message types they declare and listed per route in the manifest.

```csharp
// Wolverine: load the order, stop if it has shipped
public static class CancelOrderHandler
{
    public static async Task<(HandlerContinuation, Order?)> LoadAsync(CancelOrder cmd, OrdersDb db, CancellationToken ct)
    {
        var order = await db.Orders.FindAsync([cmd.OrderId], ct);
        return order is { Status: not OrderStatus.Shipped }
            ? (HandlerContinuation.Continue, order)
            : (HandlerContinuation.Stop, null);
    }

    public static void Handle(CancelOrder cmd, Order order) => order.Cancel();
}
```

```csharp
// Sinew: a before hook, then an ordinary handler
public sealed class OnlyCancelUnshippedOrders(OrdersDb db) : IBeforeHandler<CancelOrder>
{
    public async ValueTask<HookResult> BeforeAsync(CancelOrder cmd, CancellationToken ct)
    {
        var status = await db.Orders.Where(o => o.Id == cmd.OrderId).Select(o => (OrderStatus?)o.Status).SingleOrDefaultAsync(ct);
        return status switch
        {
            null                => HookResult.NotFound($"Order {cmd.OrderId}"),
            OrderStatus.Shipped => HookResult.Invalid("Shipped orders are returned, not cancelled"),
            _                   => HookResult.Continue,
        };
    }
}
```

`NotFound` and `Invalid` become 404 and 400 ProblemDetails on HTTP bindings and quarantine with a reason on message routes. The hook runs inside the unit of work, so the handler's load of the same order hits EF Core's change tracker.

### Partitioned sequential processing: slots to keyed lanes

Wolverine hashes a group ID into a fixed number of slots, locally, per listener, sharded across queues or globally. Unrelated orders that land in the same slot wait for each other, and in native-ack mode a redelivery can reorder messages.

Sinew keeps one lane per active key. A slow or failing order delays only its own messages, and a message scheduled for retry parks its key so later messages for that key wait behind it.

```csharp
// Every lifecycle event for one order runs in sequence, in every consumer
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);

// RabbitMQ classic queues have no per-key order across competing consumers: shard by key
o.Route("orders.*").To("events").Sharded(shards: 16);

// In-process ordered work
[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<OrderConfirmed> { /* ... */ }
```

| Wolverine | Sinew |
|---|---|
| Group ID rules | `[OrderingKey]` property, `o.Ordering.ByMessage<T>(...)`, `ByTenant()`, `ByProperty(...)`, or the saga correlation ID |
| Local partitioning across slots | `[LocalQueue(..., Ordered = true)]` keyed lanes |
| Listener partitioning | Consumer host's keyed scheduler on every ordered route |
| Sharded partitioning across queues | `.Sharded(n)` with shards leased to instances |
| Slot count | `MaxActiveKeys` bounds memory; idle lanes are evicted |
| Retry may reorder | Key parked until success or poison policy: `OnPoison.ParkKey` (default) or `OnPoison.SkipAndContinue` |

At startup the host picks native ordering when the transport has it (Kafka partition key, Service Bus sessions), otherwise sharded publishing, otherwise it refuses to start. See [partitioning](/guide/messaging/partitioning) and the [partitioned processing diagram](/diagrams/07-partitioned-sequential-processing.html).

### Topics: BroadcastToTopicAsync to PublishToTopicAsync

```csharp
// Wolverine: any topic string goes straight to the broker
await bus.BroadcastToTopicAsync("pricing.au.flash-sale", new PriceChanged(sku, "au", "flash-sale", price));

// Sinew: declared pattern, durable through the outbox
o.Topics.Allow("pricing.{region}.*");
await dispatcher.PublishToTopicAsync("pricing.au.flash-sale", new PriceChanged(sku, "au", "flash-sale", price), ct);
```

Differences: a runtime topic that matches no declared pattern is rejected at dispatch, and analyzer SNW0303 flags literal topics that cannot match. The pattern appears in the manifest, so new destinations show up in review. Topic publishes go through the outbox like any integration event. Static topics can be declared on the message with `[Topic("pricing.{Region}.{Category}")]`, and subscribers filter with `[Subscribe("pricing.au.*")]`. Azure Service Bus is supported through subject filters. See [topics and broadcast](/guide/messaging/topics-and-broadcast).

### Sagas

```csharp
// Wolverine
public sealed class CheckoutSaga : Saga
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }

    public static (CheckoutSaga, CheckoutTimeout) Start(OrderPlaced e) =>
        (new CheckoutSaga { Id = e.OrderId, Total = e.Total }, new CheckoutTimeout(e.OrderId));

    public AuthorizePayment Handle(StockReserved e) => new(e.OrderId, Total);

    public OrderCancelled Handle(StockReservationFailed e)
    {
        MarkCompleted();
        return new OrderCancelled(e.OrderId, "OutOfStock");
    }

    public ReleaseStock Handle(CheckoutTimeout timeout) => new(Id);
}

public sealed record CheckoutTimeout(Guid Id) : TimeoutMessage(TimeSpan.FromMinutes(15));
```

```csharp
// Sinew
public sealed class CheckoutState : SagaState
{
    public Guid OrderId { get; set; }
    public decimal Total { get; set; }
    public string? CancelReason { get; set; }
}

[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00", StartedBy = typeof(OrderPlaced))]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    public void Handle(OrderPlaced e)            => State.Total = e.Total;
    public void Handle(StockReserved e)          => Send(new AuthorizePayment(e.OrderId, State.Total));
    public void Handle(StockReservationFailed e) => Complete(new OrderCancelled(e.OrderId, "OutOfStock"));
    public void Handle(PaymentDeclined e)        => Compensate("PaymentDeclined");
    public void OnTimeout()                      => Compensate("Timeout");
    public void Handle(StockReleased e)          => Complete(new OrderCancelled(e.OrderId, State.CancelReason!));

    private void Compensate(string reason)
    {
        State.CancelReason = reason;
        Send(new ReleaseStock(State.OrderId));
    }
}
```

| Wolverine | Sinew |
|---|---|
| Saga class holds its own state | State in a separate `SagaState` class |
| Static `Start` method | `StartedBy = typeof(...)` |
| Correlation by `Id` or `[SagaIdentity]` | `CorrelateBy = "OrderId"`; SNW0402 if a handled message lacks it |
| Return values cascade | `Send`, `Publish`, `Reply`, `Schedule` |
| `MarkCompleted()` | `Complete()` or `Complete(finalEvent)`; state kept as a tombstone for late messages |
| `TimeoutMessage` | `Timeout` on the attribute plus `OnTimeout()` |
| `NotFound` static method | `static void NotFound(TMessage m)` |
| Handlers may be async and inject services | Synchronous, no I/O (SNW0401); move I/O to a command handler |

Saga messages are ordered by the correlation ID, so one saga instance never processes two messages at once. See [sagas](/guide/sagas).

### Error policies

| Wolverine | Sinew |
|---|---|
| `OnException<T>().RetryTimes(n)` | `.On<T>().RetryInline(n)` |
| `RetryWithCooldown(...)` | `RetryWithCooldown(...)` |
| `ScheduleRetry(...)` | `ThenSchedule(n, Backoff.Exponential(...).WithJitter())` |
| `MoveToErrorQueue()` | `Quarantine()` |
| `Discard()` | `Discard()` (audited) |
| `Requeue()` | No equivalent; SNW0302 rejects order-breaking actions on ordered routes; use `ThenSchedule` |
| `PauseThenRequeue(...)` | `PauseListener(duration)` |
| Listener circuit breaker | `o.Errors.Listener("payments").CircuitBreaker(...)` |
| Custom continuation | `Custom<TAction>()` |
| Fault events | `PublishFault()` publishes `Fault<TMessage>` |

```csharp
o.Errors.For<AuthorizePayment>()
    .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
    .On<GatewayThrottledException>().PauseListener(TimeSpan.FromSeconds(30))
    .On<ContractException>().Quarantine()
    .OnExhausted().PublishFault();
```

Error policies are per message type, per exception, or by attribute (`[Retry(3)]`). See [error handling](/guide/handlers/error-handling).

### Durability modes

| Wolverine | Sinew |
|---|---|
| `DurabilityMode.Balanced` (default) | Default. The relay, scheduled and recurring messages are coordinated by leases with fencing tokens; there is no leader node |
| `DurabilityMode.Solo` | No separate mode; leases work the same with one instance |
| `DurabilityMode.Serverless` | `Sinew.Hosting.Serverless`: no background agents; the outbox is flushed after commit within the invocation, with CDC or a timer-triggered sweeper as the backstop |
| `DurabilityMode.MediatorOnly` | Reference `Sinew` without `Sinew.Messaging` |
| Durable outbox on an endpoint | `DeliveryMode.Durable`, the default for integration events and remote commands |
| Durable inbox on a listener | Dedupe strategy `Inbox` (default at T1–T2), or `OffsetCheckpoint`, or `HandlerIsIdempotent` |
| Buffered in-memory endpoint | `[Delivery(DeliveryMode.BestEffort)]`, or a buffered `[LocalQueue]` |
| Inline processing | How the consumer host always works: handler, commit with dedupe record, then settle with the broker |
| `AutoApplyTransactions()` | `[Transactional]` on the command |

### Configuration

```csharp
// Wolverine
builder.Host.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(builder.Configuration.GetConnectionString("Orders")!);
    opts.UseEntityFrameworkCoreTransactions();
    opts.Policies.AutoApplyTransactions();
    opts.UseKafka(builder.Configuration.GetConnectionString("Kafka")!);
    opts.PublishMessage<OrderPlaced>().ToKafkaTopic("orders");
    opts.UseAzureServiceBus(builder.Configuration.GetConnectionString("ServiceBus")!);
    opts.PublishMessage<AuthorizePayment>().ToAzureServiceBusQueue("payments");
});
```

```csharp
// Sinew: infrastructure in one place; message routing by wire name
builder.Services.AddSinew(o => o.UseEntityFrameworkCore<OrdersDb>());
```

```json
{
  "Sinew": {
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": { "orders.*": "events", "payments.*": "commands" }
  }
}
```

Routes match `[Message]` names, not .NET types, so a route covers a family of messages and survives class renames. At startup the host checks every route against its transport's capabilities and refuses to start if, for example, an ordered route points at a transport mode that cannot order.

### Behavioural differences to check

- **Unknown messages** are quarantined with a reason instead of logged and discarded.
- **Broadcast to instances** requires a handler for the message type in every instance (an analyzer checks it); Wolverine drops such messages silently on nodes without one.
- **Handlers of one event are isolated by default**, with their own retries and dedupe records.
- **Saga handlers cannot do I/O.** Move gateway calls and queries into command handlers that the saga sends to.
- **Topics are governed.** Undeclared runtime topics are rejected.
- **No `Requeue`.** Order-preserving retries replace it.
- **Message identity.** IDs are UUIDv7 and are never reused; a redelivered ID with a different payload is quarantined as `IdConflict`.
- **HTTP.** `MapCommand`, `MapQuery` and `MapStream` cover the common cases; Wolverine.HTTP is richer. Keep complex endpoints as minimal APIs that call `IDispatcher`.

## Coexistence through a bridge adapter

You do not have to migrate a service, or a system, in one go. Two patterns let Wolverine and Sinew run together. In both, the one-owner rule applies per flow.

### Pattern 1: Wolverine as the transport host, in one process

When a service's broker topology, credentials and operations are all built around Wolverine, keep Wolverine as the transport host and put it behind Sinew's transport interface with the bridge adapter (`Sinew.Interop.Wolverine`). Feature code moves to Sinew handlers; Wolverine keeps sending and receiving on the queues it already owns.

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseRabbitMq(builder.Configuration.GetConnectionString("RabbitMq")!);
    // existing listeners and publishing rules stay as they are
});

builder.Services.AddSinew(o =>
{
    o.UseEntityFrameworkCore<OrdersDb>();
    o.AddTransport("legacy", t => t.UseWolverineBridge());
    o.Route("orders.*").To("legacy");
});
```

For a bridged flow:

| Concern | Owner |
|---|---|
| Outbox for outgoing messages | Sinew; Wolverine forwards to the broker without its own durable outbox for that endpoint |
| Dedupe for incoming messages | Sinew; Wolverine's durable inbox is turned off for that listener |
| Retries and quarantine | Sinew error policies |
| Settlement with the broker | Wolverine, after Sinew returns its settlement decision |
| Broker connections and topology | Wolverine |

This is also the architecture's exit ramp: if the pilot shows Wolverine already meets the messaging needs, Sinew ships as core, policy and manifest, and Wolverine stays behind the bridge permanently.

### Pattern 2: two services on a shared broker

When services migrate one at a time, a migrated service and a Wolverine service exchange messages over the broker. Sinew writes CloudEvents 1.0 envelopes by default, mapped to broker headers through the CloudEvents protocol bindings; configure the Wolverine side for CloudEvents interoperability, or use raw JSON with an explicit message-type mapping. Map each wire name to the Wolverine message type on the Wolverine side; never resolve .NET type names from the wire on the Sinew side.

### Moving a flow

1. **Pick one flow**, for example `OrderPlaced` from Orders to Inventory.
2. **Freeze its contract.** Give the message a `[Message]` name and version; run `dotnet sinew diff` in CI from now on.
3. **Move the consumer first.** Deploy the Sinew consumer reading the same destination with its own dedupe strategy. Turn off the Wolverine handler for that message in the same release, so only one consumer owns it.
4. **Move the producer.** Switch the publisher to `IDispatcher.PublishAsync`. Before switching, let Wolverine's outbox for that message drain to zero, or transfer the pending rows.
5. **Watch** duplicates-detected, quarantine count and consumer lag for a full business cycle.
6. **Remove** the Wolverine routing rule and handler.

::: warning
Do not run the Wolverine and Sinew outboxes for the same message type at the same time. Two outboxes mean two message IDs for one business event, and neither inbox can recognise the other's duplicate.
:::

## From MassTransit

MassTransit v8 is Apache-2.0 with support ending on 31 December 2026; v9 is commercial. The concepts map closely, and the MassTransit envelope mapper lets a migrated service exchange messages with services still on MassTransit.

### Concept mapping

| MassTransit | Sinew | Notes |
|---|---|---|
| `IConsumer<T>`, `ConsumeContext<T>` | `IEventHandler<T>` or `ICommandHandler<T>`, plus `IMessageContext` | |
| `IBus`, `IPublishEndpoint.Publish` | `IDispatcher.PublishAsync` | Staged in the outbox |
| `ISendEndpointProvider.GetSendEndpoint(uri)` + `Send` | `SendAsync(remoteCommand)` with a route in configuration | No queue URIs in feature code |
| `IRequestClient<T>`, `RespondAsync` | `RequestAsync<TReply>` (discouraged), saga `Reply(...)` | |
| `AddMediator` | Core in-process dispatch | Same pipeline as messaging |
| `ConsumerDefinition` (endpoint, concurrency, retry) | Attributes (`[LocalQueue]`, `[Retry]`, `[Timeout]`) and `o.Errors` | |
| `UseMessageRetry(r => r.Immediate(n))` | `RetryInline(n)` | |
| `r.Intervals(...)` | `RetryWithCooldown(...)` | |
| `UseDelayedRedelivery(...)` | `ThenSchedule(n, Backoff)` | Through the store, with jitter |
| `_error` queue | Quarantine | Native DLQ is mirrored |
| `Fault<T>` | `PublishFault()` publishes `Fault<TMessage>` | |
| `_skipped` queue | Quarantine with a reason | |
| `AddEntityFrameworkOutbox`, `UseBusOutbox` | Unit-of-work outbox, always on for durable routes | |
| EF outbox inbox | Dedupe strategy `Inbox` | Or offset checkpoint at high volume |
| `MassTransitStateMachine<T>`, `SagaStateMachineInstance` | `Saga<TState>` with `Handle` methods | Synchronous, no I/O |
| `CorrelateById`, `CorrelatedBy<Guid>` | `[Saga(CorrelateBy = "OrderId")]` | |
| State machine `Schedule`, `SchedulePublish` | Saga `Schedule(...)`, `ScheduleAsync` | |
| Routing slips (Courier) | No equivalent; use Temporal or Durable Task through [workflows](/guide/workflows) | |
| Job consumers | Durable local queues, or a workflow engine | |
| Kafka and Event Hubs riders | First-class transports with the same guarantees as queues | |
| `ITestHarness` | `TestHost` | |

### Interop with services still on MassTransit

The `Sinew.Interop.MassTransit` mapper reads and writes MassTransit's JSON envelope (message ID, conversation and correlation IDs, message type URNs, headers) and translates it to and from the CloudEvents envelope. Message type URNs are mapped explicitly, which keeps the wire-contract allowlist intact:

```csharp
o.AddTransport("legacy", t => t
    .UseRabbitMq("RabbitMq")
    .Envelope(EnvelopeFormat.MassTransit, map =>
    {
        map.Map<OrderPlaced>("urn:message:Shop.Contracts:OrderSubmitted");
        map.Map<StockReserved>("urn:message:Shop.Contracts:StockReserved");
    }));

o.Route("orders.*").To("legacy");
```

MassTransit message IDs are GUIDs and are kept as the Sinew message ID, so dedupe works across the boundary. Messages with an unmapped URN are quarantined as `UnknownContract`, never deserialized by guessing a type.

### Consumer before and after

```csharp
// MassTransit
public sealed class ReserveStockConsumer(InventoryDb db) : IConsumer<OrderPlaced>
{
    public async Task Consume(ConsumeContext<OrderPlaced> context)
    {
        // ... conditional updates per line ...
        await db.SaveChangesAsync(context.CancellationToken);
        await context.Publish(new StockReserved(context.Message.OrderId));
    }
}
```

```csharp
// Sinew: stock writes, StockReserved and the dedupe record commit together
public sealed class ReserveStock(InventoryDb db, IDispatcher dispatcher) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        // ... conditional updates per line ...
        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

## From NServiceBus

NServiceBus is RPL-1.5 or commercial. Its handler, saga and recoverability concepts map directly.

### Concept mapping

| NServiceBus | Sinew | Notes |
|---|---|---|
| `IHandleMessages<T>` | `ICommandHandler<T>` or `IEventHandler<T>` | |
| `IMessageHandlerContext.Send`, `Publish` | `IDispatcher.SendAsync`, `PublishAsync` | Staged in the outbox |
| `IMessageHandlerContext.Reply` | Saga `Reply(...)` | |
| `IMessageSession` outside handlers | `IDispatcher` | |
| `NServiceBus.ICommand`, `NServiceBus.IEvent` markers | `Sinew.ICommand`, `IEvent` / `IIntegrationEvent` | Same simple names; use namespace aliases while both are referenced |
| Unobtrusive conventions | `[Message]` names on contracts; `Sinew.Abstractions` targets netstandard2.0 | |
| `routing.RouteToEndpoint(typeof(AuthorizePayment), "Payments")` | `o.Route("payments.*").To("commands")` | |
| `Saga<TData>`, `IAmStartedByMessages<T>`, `ConfigureHowToFindSaga` | `Saga<TState>`, `[Saga(CorrelateBy = ..., StartedBy = ...)]` | |
| `RequestTimeout<T>(...)`, `IHandleTimeouts<T>` | `Schedule(msg, delay)` or `[Saga(Timeout = ...)]` with `OnTimeout()` | |
| `MarkAsComplete()` | `Complete()` | Tombstone kept for late messages |
| `IHandleSagaNotFound` | `static void NotFound(TMessage m)` | |
| Immediate retries | `RetryInline(n)` | |
| Delayed retries | `ThenSchedule(n, Backoff)` | |
| Error queue, ServicePulse retry | Quarantine, `dotnet sinew quarantine replay` | Access-controlled and audited |
| `EnableOutbox()` | Unit-of-work outbox | |
| `SynchronizedStorageSession` | `IUnitOfWork` | |
| `SendOptions.DelayDeliveryWith(...)` | `ScheduleAsync(msg, delay, ct)` | |
| Pipeline `Behavior<TContext>` | `IBehavior<TMessage, TResult>` | |
| `TestableMessageHandlerContext` | `FakeDispatcher` | |

### Interop with services still on NServiceBus

The `Sinew.Interop.NServiceBus` mapper translates NServiceBus headers (`NServiceBus.MessageId`, `NServiceBus.EnclosedMessageTypes`, `NServiceBus.ConversationId`, `NServiceBus.CorrelationId`) to and from the CloudEvents envelope. Enclosed message types are assembly-qualified type names on the NServiceBus side; map them explicitly:

```csharp
o.AddTransport("legacy", t => t
    .UseAzureServiceBus("ServiceBus")
    .Envelope(EnvelopeFormat.NServiceBus, map =>
        map.Map<AuthorizePayment>("Shop.Payments.Messages.AuthorizePayment, Shop.Payments.Messages")));

o.Route("payments.*").To("legacy");
```

Point the route at the NServiceBus endpoint's input queue for commands, and at the topic NServiceBus publishes to for events. Run `dotnet sinew explain AuthorizePayment` to confirm the physical destination before switching traffic.

## Migration checklist

- [ ] Reason for moving written down (governance, AOT, portability, scale, licence); event-sourced services excluded.
- [ ] Flows listed with their current owner of outbox, dedupe, retries and settlement.
- [ ] Coexistence pattern chosen per service: bridge adapter in process, or interop on a shared broker.
- [ ] Every migrated message has a `[Message]` name and version; manifest diff running in CI.
- [ ] Interop type mappings declared explicitly; unmapped types quarantine.
- [ ] Error policies ported; any `Requeue` on ordered routes replaced with `ThenSchedule`.
- [ ] Saga handlers free of I/O; timeouts moved to `[Saga(Timeout = ...)]` or `Schedule`.
- [ ] Old outbox drained or transferred before each producer switch.
- [ ] Duplicates-detected, quarantine and lag dashboards watched for one business cycle per flow.
- [ ] Old routing rules and handlers removed after each flow moves.

## Related

- [Choosing Sinew](/introduction/choosing)
- [Messaging overview](/guide/messaging/)
- [Partitioning](/guide/messaging/partitioning)
- [Sagas](/guide/sagas)
- [Error handling](/guide/handlers/error-handling)
- [Transports](/guide/transports/)
