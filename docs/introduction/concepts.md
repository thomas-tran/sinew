# Concepts

This page introduces the vocabulary used across the documentation. Feature developers need seven concepts; platform engineers add five more. Each section ends with a link to the guide page that covers it in depth.

## The seven concepts for feature developers

| Concept | Plain meaning | In code |
|---|---|---|
| Message | A request to do something, or a fact that happened | `ICommand`, `ICommand<T>`, `IQuery<T>`, `IEvent`, `IIntegrationEvent`, `IStreamQuery<T>` |
| Handler | The class that does the work for a message | `ICommandHandler<,>`, `IQueryHandler<,>`, `IEventHandler<>` |
| Dispatcher | What you call to send a message | `IDispatcher.SendAsync`, `PublishAsync`, `StreamAsync` |
| Access | Who may call a route | Internal by default; `[Access(...)]` when exposed |
| Binding | Where a route is reachable from | `app.MapCommand<T>(...)`, a transport route, or an MCP tool |
| Behavior | Code that runs around many handlers | `IBehavior<TMessage, TResult>` |
| Saga | A multi-step process across services, with compensation | `Saga<TState>` |

## Messages

A message is an immutable record. Its interface says what kind of message it is, and that decides how it is delivered.

| Interface | Meaning | Handlers | Leaves the process? |
|---|---|---|---|
| `IQuery<TResult>` | Read data | Exactly one | No |
| `ICommand` / `ICommand<TResult>` | Change state | Exactly one | Only as a remote command |
| `IEvent` | Something happened; other parts of this service may react | Zero or more | No |
| `IIntegrationEvent` | Something happened; other services may react | Zero or more, anywhere | Yes, through the outbox |
| `IStreamQuery<TItem>` | Read a sequence of items as they are produced | Exactly one | No |

```csharp
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;                       // query
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;  // command with result
public sealed record CancelOrder(Guid OrderId) : ICommand;                              // command, no result

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId, Guid CustomerId,
    IReadOnlyList<OrderLine> Lines, decimal Total) : IIntegrationEvent;                 // crosses services

public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;      // streamed answer
```

**Stable names.** A message that crosses a process boundary needs a stable wire name and version: `[Message("orders.order-placed", Version = 1)]`. Routing, schema-compatibility checks and the manifest all use the name, never the .NET type name, so you can rename or move the class without breaking consumers. Integration events and remote commands without a name fail the build (SNW0102).

**Remote commands.** A command with a `[Message]` name and no handler in the current service is a remote command. `SendAsync` stages it in the outbox, and it is delivered to the one service that owns it. `AuthorizePayment`, sent from Orders to Payments over Service Bus, is the example used throughout.

**`IEvent` versus `IIntegrationEvent`.** `IEvent` never leaves the process. `IIntegrationEvent` derives from `IEvent`, so the same `IEventHandler<T>` interface handles both, but an integration event always goes through the outbox and can reach other services.

See [messages](/guide/messages).

## Which interface do I use?

| I want to... | Use | E-commerce example | Delivery |
|---|---|---|---|
| Read data | `IQuery<T>` | `GetProduct`, `GetCart` | In-process |
| Change state in this service | `ICommand` / `ICommand<T>` | `AddToCart`, `PlaceOrder` | In-process, transactional if enabled |
| Let other parts of this service react | `IEvent` | Cart abandoned, send a reminder | In-process, sequential by default |
| Tell other services something happened | `IIntegrationEvent` + `[Message]` | `OrderPlaced` | Outbox, at-least-once, effects deduplicated |
| Ask another service to do one thing | `ICommand` + `[Message]`, routed to a transport | `AuthorizePayment` | Outbox, one consumer |
| Coordinate several services with compensation | `Saga<TState>` | Checkout | Outbox and saga state, one transaction |
| Send high-volume, loss-tolerant signals | `IIntegrationEvent` + `[Delivery(DeliveryMode.BestEffort)]` | `ProductViewed` | Direct, at-most-once |
| Stream results | `IStreamQuery<T>` | Shopping assistant answer | In-process `IAsyncEnumerable<T>` |
| Expose to HTTP or AI agents | `[Access]` + `MapCommand` / `MapMcpTools` | `PlaceOrder`, `GetOrderStatus` | In-process behind the binding |

**Do not** use integration events for request/reply between services, read another service's database from a handler, do I/O inside a saga handler, or catch and swallow exceptions inside handlers to avoid retries.

## Handlers

A handler implements one interface per message it handles. All handler methods return `ValueTask` or `ValueTask<T>` and take a `CancellationToken` last.

```csharp
public sealed class CancelOrderHandler(OrdersDb db) : ICommandHandler<CancelOrder>
{
    public async ValueTask HandleAsync(CancelOrder cmd, CancellationToken ct)
    {
        var order = await db.Orders.SingleAsync(o => o.Id == cmd.OrderId, ct);
        order.Cancel();
    }
}
```

- The source generator finds handlers at build time. There is no registration and no assembly scanning.
- A command or query has exactly one handler. None is a build error (SNW0001); more than one is a build error (SNW0002).
- An event can have many handlers. When it arrives through a transport, each handler is an independent consumer with its own retries, dedupe record and quarantine, so a failing email handler never re-runs the loyalty handler.
- The handler runs in the caller's DI scope. Inject your `DbContext` and services through the constructor.
- `IMessageContext` gives a handler the message ID, correlation and causation IDs, tenant, attempt number, headers and an `IdempotencyKey` that stays the same across retries.

See [handlers](/guide/handlers/).

## The dispatcher

`IDispatcher` is the single entry point for every kind of message.

| Method | Use |
|---|---|
| `SendAsync` | Run a command or query and get its result; stage a remote command |
| `TrySendAsync` | Same as `SendAsync`, but returns `DispatchResult<T>` instead of throwing for expected failures (shed, denied, invalid, not found, conflict) |
| `PublishAsync` | Publish an event: in-process handlers for `IEvent`, the outbox for `IIntegrationEvent` |
| `PublishToTopicAsync` | Publish an integration event to a topic known only at runtime |
| `BroadcastToInstancesAsync` | Send a control message to every running instance of this service |
| `StreamAsync` | Run a stream query |
| `ScheduleAsync`, `CancelScheduledAsync` | Deliver a message later; cancel it in the same transaction as your business change |
| `RequestAsync` | Request/reply between services (discouraged; prefer HTTP, gRPC or a saga) |
| `AsSystem`, `ForTenant` | Act as the system or another tenant; restricted and audited |

See [messaging overview](/guide/messaging/) and [sending and publishing](/guide/messaging/sending-and-publishing).

## Routes, bindings and access

A **route** is one message type and its handler, with an ID, an access level and its bindings. It is not an ASP.NET Core route.

A **binding** is a way a route is reached from outside the process: an HTTP endpoint (`MapCommand`, `MapQuery`, `MapStream`), a transport destination, or an MCP tool for AI agents.

**Routes are internal until bound.** An internal route can be called only from code in the same process. Once you bind a route, it must declare who may call it:

```csharp
[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;
```

`Policy` names an ASP.NET Core authorization policy. `Callers` lists the caller kinds allowed; the default is `User | Service | Workload` (Workload is the consumer host calling on behalf of a transport), so an AI agent can call a route only if the route says so. A bound route without `[Access]` fails the build (SNW0101).

See [access](/guide/security/access).

## Caller identity

Every dispatch has a caller, set by the entry adapter that received the request. Handlers can inject `ICallerContext` to read it.

| Entry | Caller kind | Identity |
|---|---|---|
| ASP.NET Core | `User` or `Service` | Verified claims from host authentication |
| Consumer host | `Workload` | The consuming service's identity; the original user is kept for audit only |
| Background job | `System` | `CallerContext.System("job-name")` |
| MCP tool | `Agent` | The agent's identity plus the user it acts for, never the user's full privileges |
| IoT ingress | `Device` | Device identity verified by the IoT broker |

Nested dispatch inherits the caller and the remaining deadline. **Deadlines stop at the outbox**: a durable message never inherits a request's deadline, because dropping `OrderPlaced` when an HTTP timeout passes would lose an order. Message types that really expire declare it with `[Expires(Seconds = 300)]`, and expired messages go to quarantine.

## The pipeline

Every dispatch runs the same fixed stages. You add your own code in the behaviors slot and through hooks.

| # | Stage | What it does |
|---|---|---|
| 1 | Telemetry | Traces and metrics; skipped when nothing listens |
| 2 | Admission | Rejects expired deadlines, limits concurrency, sheds by priority under overload |
| 3 | Access guard | Checks the caller against the route's access policy |
| 4 | Rate limit | Per user, tenant or route |
| 5 | Validation | `IValidator<TMessage>`, DataAnnotations and `Microsoft.Extensions.Validation` attributes |
| 6 | Resource authorization | Optional `IResourceAuthorizer<TMessage>` for checks that need data, such as "this cart belongs to the caller" |
| 7 | **Behaviors** | Your cross-cutting code, ordered |
| 8 | Unit of work | Idempotency reservation, then hooks and handler, then save and commit |
| 9 | Handler | Your code |

Because the pipeline for each route is generated at build time, `dotnet sinew explain PlaceOrder` can print it, and the manifest records it. A reviewer sees when a route loses auditing.

**Behaviors** wrap everything after them and can short-circuit (caching, timing, feature flags). **Hooks** run inside the unit of work at fixed points: before the handler (`IBeforeHandler<T>`), after it (`IAfterHandler<T, R>`), after commit (`IAfterCommit<T, R>`) and always (`IFinallyHandler<T>`). **Exception handlers** can return a fallback result; **exception actions** run a side effect and rethrow.

See [middleware](/guide/handlers/middleware) and [validation](/guide/handlers/validation).

## Delivery modes

| Mode | Guarantee | Typical latency | E-commerce use |
|---|---|---|---|
| Local | In-process call | Nanoseconds | `GetProduct`, `PlaceOrder` |
| Durable | At-least-once delivery; effects deduplicated | Milliseconds | `OrderPlaced`, `AuthorizePayment` |
| BestEffort | At-most-once, no outbox | Sub-millisecond | `ProductViewed` |

Durable is the default for integration events and remote commands.

## Unit of work and the outbox

When a command is `[Transactional]`, the framework opens a unit of work around the handler. After the handler returns, it saves your changes, the idempotency receipt, any saga state and any outbox rows in **one database transaction**. Either all of them commit or none do.

Publishing an integration event inside the handler writes an outbox row rather than calling the broker. After commit, the **relay** sends the row to the transport. If the broker is down, the row waits; the order is never lost and never sent without being committed.

```mermaid
stateDiagram-v2
    [*] --> Staged: PublishAsync in a transaction
    Staged --> Ready: commit
    Ready --> Claimed: relay claims (or CDC reads)
    Claimed --> Ready: lease expired (same message ID)
    Claimed --> Delivered: broker accepted
    Delivered --> Processed: handler committed, or duplicate
    Delivered --> RetryScheduled: transient failure
    RetryScheduled --> Ready: due
    RetryScheduled --> Quarantined: retries exhausted
    Delivered --> Quarantined: invalid
```

The full lifecycle is in the [message lifecycle diagram](/diagrams/04-message-lifecycle.html), and the relay and consumer sequence in [diagram 2b](/diagrams/02b-relay-consume-sequence.html).

See [durability](/guide/durability/).

## Effectively-once processing

No network system delivers exactly once. Sinew delivers at least once and applies every effect once. On the consumer side, a **dedupe record** is committed in the same transaction as the handler's writes. Three strategies are available per consumer:

| Strategy | How it works | Use for |
|---|---|---|
| Inbox | One row per (tenant, consumer, message ID) | Default; any transport |
| Offset checkpoint | Per partition: a watermark plus the completed offsets above it | Kafka consumer groups and Event Hubs at high volume |
| Handler is idempotent | No record; the write itself is idempotent (upsert with version) | Projections, search indexing |

The same idea applies at every layer, from the `Idempotency-Key` on `POST /orders` to `IMessageContext.IdempotencyKey` passed to a payment gateway. See [idempotency](/guide/durability/idempotency).

## Ordering keys

Messages about the same order, SKU or customer must often run one at a time and in order, while messages about different keys run in parallel. Mark one property with `[OrderingKey]`, or declare a rule in configuration:

```csharp
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);
```

The framework keeps one lane per active key, uses the broker's native ordering when it has one (Kafka partition key, Service Bus sessions), and shards the route when it does not. A failing message parks only its own key. See [partitioning](/guide/messaging/partitioning) and the [partitioned processing diagram](/diagrams/07-partitioned-sequential-processing.html).

## Sagas

A saga coordinates several services and compensates when a step fails. Saga handlers are synchronous and do no I/O: they update state and emit messages, and the framework saves the state and stages the messages in one transaction.

```csharp
[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00")]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    public void Handle(OrderPlaced e)            => State.Total = e.Total;
    public void Handle(StockReserved e)          => Send(new AuthorizePayment(e.OrderId, State.Total));
    public void Handle(StockReservationFailed e) => Complete(new OrderCancelled(e.OrderId, "OutOfStock"));
    // ...
}
```

Long processes with human steps go to a workflow engine. See [sagas](/guide/sagas), [workflows](/guide/workflows) and the [checkout saga diagram](/diagrams/06-checkout-saga-lifecycle.html).

## The five concepts for platform engineers

| Concept | Meaning | Configured with |
|---|---|---|
| Transport | The broker adapter: Azure Service Bus, Kafka, RabbitMQ, Event Hubs, MQTT, Dapr, database queues, in-memory, durable-local | `o.AddTransport("events", t => t.UseKafka("Kafka"))` or `Sinew:Transports` |
| Message store | Outbox, inbox or offset checkpoints, idempotency receipts, saga state and quarantine, in the service's own database | `o.UsePostgreSql(...)` or `Sinew:Store` |
| Relay | Moves committed outbox rows to the transport: signal + sweeper, or CDC | `Sinew:Relay:Mode` |
| Scale tier | Which high-volume features are on (T1 to T4) | `o.ScaleTier = ScaleTier.T2` |
| Manifest | The reviewable list of routes, access levels, schemas and bindings | `dotnet sinew manifest` and `diff` |

**Capabilities.** Each transport declares what its broker does natively (settlement, ordering, deduplication, delayed delivery, dead-lettering, lease renewal, message size). The framework fills every gap from the database, so a route behaves the same on Service Bus, RabbitMQ or Kafka. At startup the host checks that each transport can satisfy every route's needs and refuses to start if it cannot.

**Scale tiers.**

| Tier | Per service | Configuration |
|---|---|---|
| T1 | ≤ 1k msg/s | Signal + sweeper relay, inbox table, JSON |
| T2 | 1k–20k msg/s | Partitioned outbox, sharded relays, batch consumers |
| T3 | 20k–200k msg/s | CDC relay, offset-checkpoint dedupe, key-parallel consumers, admission control |
| T4 | 200k+ msg/s, multi-region | Cells per region, Kafka-native streams, compact envelope, claim check |

Tier boundaries are planning estimates to be validated by benchmarks. See [scale tiers](/guide/hyperscale/scale-tiers), [transports](/guide/transports/) and [stores](/guide/stores/).

## Three levels of use

| Level | Share of use cases (target) | What you write | Example |
|---|---|---|---|
| 1. In-process | ~80% | Message and handler; inject `IDispatcher` and call `SendAsync` | `GetProduct`, `AddToCart` |
| 2. Exposed or integrated | ~15% | Level 1 plus `[Access]`, `MapCommand`, or `IIntegrationEvent` | `PlaceOrder`, `OrderPlaced` |
| 3. Advanced | ~5% | Sagas, admission priorities, ordering keys, batch handlers, error policies | Checkout saga, flash-sale admission |

Everything at levels 2 and 3 is opt-in and never required for the common case. The [developer path diagram](/diagrams/03-developer-workflow.html) shows the flow.

## Glossary

| Term | Meaning |
|---|---|
| Admission | The pipeline stage that drops expired work, limits concurrency and sheds low-priority work under overload |
| Cell | A full copy of a service stack serving a slice of customers, so failures stay contained |
| Claim check | Storing a large payload in blob storage and sending a reference |
| Inbox / offset checkpoint | Records of what a consumer has processed, written with its effects |
| Lease / fencing token | A time-limited claim with a token that stops a stale worker from applying its work |
| Quarantine | Messages that need an operator: poison, invalid or out of retries |
| Relay | The worker that moves committed outbox rows to the transport |

## Related

- [Getting started](/introduction/getting-started)
- [Handlers](/guide/handlers/)
- [Messaging overview](/guide/messaging/)
- [Durability](/guide/durability/)
- [Access](/guide/security/access)
- [Design overview](/design/)
