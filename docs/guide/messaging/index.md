# Messaging

::: info Status
Built today, in the `Sinew.Messaging` package: [envelope and contracts](/guide/messaging/envelope-and-contracts), [transports and the conformance kit](/guide/messaging/transports-and-conformance) (in-memory transport only), [outbox and relay](/guide/messaging/outbox-and-relay), [consumer and inbox](/guide/messaging/consumer-and-inbox) and [lightweight sagas](/guide/messaging/lightweight-sagas). `PublishAsync` of an `IIntegrationEvent` writing to the outbox, with `[Message]` contracts and `AddSinewMessaging`, is built and described on [publishing integration events](/guide/messaging/publishing-integration-events); the registration code on this page (`AddSinew(o => ...)`, configuration sections, routes) and the other pages in this section are the planned design and are not available yet.
:::


Messaging is how a service tells other services that something happened, or asks one other service to do something, without calling it directly. In Sinew you use the same `IDispatcher` and the same handler interfaces for in-process calls and for messages that cross a broker. What changes is the message type you declare and the delivery mode the framework picks for it.

This page explains the three delivery modes, what `PublishAsync` and `SendAsync` do for each kind of message, and how to choose. The pages below it cover each feature in depth.

## Quick start

The Orders service places an order and tells the rest of the platform about it. Inventory reacts by reserving stock.

```csharp
// Contracts (shared package)
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;

// Orders service
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        // Staged in the outbox. Commits with the order; sent after commit.
        await dispatcher.PublishAsync(
            new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);

        return new OrderReceipt(order.Id);
    }
}
```

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": { "Provider": "Kafka", "ConnectionStringName": "Kafka" }
    },
    "Routes": { "orders.*": "events" }
  }
}
```

```csharp
// Inventory service: the same handler interface as a local event
public sealed class ReserveStock(InventoryDb db, IDispatcher dispatcher) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        // conditional stock updates, then:
        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

That is the whole feature-code side. The handler never calls `SaveChangesAsync`, never talks to Kafka and never writes a dedupe record. The unit of work commits the order, the idempotency receipt and the outbox row in one transaction; the relay sends the row after commit; the Inventory consumer host commits the stock changes, the outgoing `StockReserved` and the duplicate-detection record in one transaction, then settles the Kafka message.

## How it works

Every durable message follows the same path:

1. **Staged.** `PublishAsync` or `SendAsync` writes an outbox row inside the current business transaction. Nothing touches the broker yet.
2. **Committed.** The unit of work commits business rows and outbox rows together. If the transaction rolls back, the message never existed.
3. **Relayed.** The relay moves committed rows to the transport, either after a commit signal (with a sweeper as a backstop) or by tailing the database change log (CDC) at higher scale tiers.
4. **Consumed.** The consumer host checks the envelope (contract, tenant, access, expiry), runs the handler and writes the dedupe record in one transaction, then settles the message with the broker.

The [message lifecycle diagram](/diagrams/04-message-lifecycle.html) shows every state a durable message moves through: Staged, Ready, Claimed, Lease expired, Delivered, Retry scheduled, Processed and Quarantined. The [durability guide](/guide/durability/) explains the outbox, relay modes and inbox in detail.

## Delivery modes

| Mode | Guarantee | Typical latency | E-commerce use |
|---|---|---|---|
| Local | In-process call; runs in the caller's DI scope and transaction | Nanoseconds | `GetProduct`, `PlaceOrder`, `CartAbandoned` |
| Durable | At-least-once delivery; effects deduplicated (effectively once) | Milliseconds | `OrderPlaced`, `AuthorizePayment`, `ReleaseStock` |
| Best effort | At-most-once; no outbox | Sub-millisecond | `ProductViewed` clickstream |

You rarely set the mode yourself. The framework derives it from the message type:

- Queries, commands with a local handler and `IEvent` types are **local**.
- `IIntegrationEvent` types and remote commands are **durable** by default.
- `[Delivery(DeliveryMode.BestEffort)]` on an integration event makes it **best effort**.

```csharp
[Message("storefront.product-viewed", Version = 1), Delivery(DeliveryMode.BestEffort)]
public sealed record ProductViewed(string Sku, Guid? UserId, DateTimeOffset At) : IIntegrationEvent;
```

### Durable

Durable delivery is the default for anything that leaves the process. The guarantee is precise:

- **At least once to the broker.** A committed message is delivered even if the relay, the broker or the consumer crashes. The message ID (UUIDv7) is assigned when the message is staged and never regenerated, so a resend after a crash carries the same ID.
- **Effects once.** The consumer's dedupe record (inbox row, offset checkpoint or an idempotent handler) commits with the handler's writes. A redelivered `OrderPlaced` never reserves stock twice. See [idempotency](/guide/durability/idempotency).
- **No deadline inheritance.** A durable message never inherits the HTTP request's deadline. Dropping `OrderPlaced` because the shopper's request timed out would lose an order. Messages that really expire declare it with `[Expires]` (see [scheduling](/guide/messaging/scheduling#expiry)).

### Best effort

Best-effort messages skip the outbox. Use them for high-volume signals where losing a few is acceptable and the cost of an outbox row per message is not: clickstream, telemetry, live dashboards.

- Inside a unit of work, best-effort messages are held in memory and sent after the commit, so a rolled-back transaction does not emit them. A crash between commit and send loses them.
- Outside a unit of work they are sent when you call `PublishAsync`.
- Consumers skip the dedupe record by default. A broker redelivery can still produce a duplicate, so best-effort handlers should tolerate one.

### Local

Local dispatch is a direct, source-generated call with no serialization and no network hop. It is covered in the [handlers guide](/guide/handlers/). The only messaging-related point is this: a local `IEvent` handler that is marked with `[LocalQueue]` runs on a background queue instead of inline, and can be made durable through the durable-local transport. See [local queues](/guide/messaging/local-queues).

## What `PublishAsync` does

`PublishAsync` is one method for two different jobs. Which job it does depends on the event type.

| Event type | What `PublishAsync` does | Who handles it | Failure isolation |
|---|---|---|---|
| `IEvent` | Runs every local handler in this process, sequentially by default (`[PublishStrategy]` changes it). Handlers on a `[LocalQueue]` are enqueued instead | Handlers in this process only | Inline handlers share the caller's call: an exception propagates to the caller |
| `IIntegrationEvent` | Stages one outbox row with the event's route, ordering key and topic | Every subscribed handler, in any service, including this one, through the transport | Each handler is an independent consumer with its own dedupe record, retries and quarantine |
| `IIntegrationEvent` with `[Delivery(DeliveryMode.BestEffort)]` | Sends directly (after commit inside a unit of work) | Subscribed handlers through the transport | Each handler independent; no dedupe record by default |

Two consequences are worth stating:

- An `IIntegrationEvent` is **not** delivered inline to handlers in the publishing service. If the Orders service itself has an `IEventHandler<OrderPlaced>` (the checkout saga does), it receives the event through its own subscription, after commit, with the same guarantees as Inventory.
- Because `IIntegrationEvent` derives from `IEvent`, changing a local event to an integration event is a one-line change to the record. The handlers do not change.

Local events are covered in [events](/guide/handlers/events).

::: info
Whether `PublishAsync` should keep covering both local and integration events, or be split into two methods, is an open design question that will be decided from developer feedback.
:::

## What `SendAsync` does

`SendAsync` dispatches a command or query to exactly one handler.

- **Local handler present:** it runs the pipeline and the handler in-process and returns the result.
- **No local handler, stable `[Message]` name, route configured:** the command is a **remote command**. `SendAsync` stages it in the outbox for the one service that owns it and returns once it is staged. The handler runs later, in the other service.

```csharp
[Message("payments.authorize-payment", Version = 1)]
public sealed record AuthorizePayment(Guid OrderId, decimal Amount) : ICommand;
```

```json
{ "Routes": { "payments.*": "commands" } }
```

```csharp
// Staged with the current transaction; consumed by the Payments service from a Service Bus queue
await dispatcher.SendAsync(new AuthorizePayment(order.Id, order.Total), ct);
```

Remote commands have three rules:

1. They implement `ICommand` (no result). A durable message cannot return a value to its sender. If you need an answer, the receiver publishes an event (`PaymentAuthorized`), which a [saga](/guide/sagas) or handler consumes. [Request/reply](/guide/messaging/request-reply) exists for migration but is discouraged.
2. They need a stable `[Message]` name. Analyzer SNW0102 fails the build without one.
3. Exactly one service consumes them. The route maps to a queue (or a Kafka consumer group in share-group or single-consumer mode), not to a fan-out topic.

Every `IDispatcher` method is described in [sending and publishing](/guide/messaging/sending-and-publishing).

## Choosing what to use

| I want to... | Declare | Call | Delivery |
|---|---|---|---|
| Let other parts of this service react | `IEvent` | `PublishAsync` | Local, inline |
| Do slow work in this service in the background | `IEvent` handler with `[LocalQueue]` | `PublishAsync` | Local queue, buffered or durable |
| Tell other services something happened | `IIntegrationEvent` + `[Message]` | `PublishAsync` | Durable |
| Ask one other service to do one thing | `ICommand` + `[Message]`, no local handler | `SendAsync` | Durable, one consumer |
| Send high-volume, loss-tolerant signals | `IIntegrationEvent` + `[Delivery(DeliveryMode.BestEffort)]` | `PublishAsync` | Best effort |
| Reach a subset of subscribers (one region) | `[Topic(...)]` or a runtime topic | `PublishAsync` / `PublishToTopicAsync` | Durable |
| Tell every running instance of this service | `IEvent` + `[Message]` | `BroadcastToInstancesAsync` | At most once per instance |
| Do something later | Any message | `ScheduleAsync` | Durable, cancellable |
| Do something on a timetable | Any command | `o.Recurring<T>(...)` | Durable, once per due time |
| Coordinate several services with compensation | `Saga<TState>` | (messages drive it) | Durable + saga state |
| Run a process for days, with human steps | Workflow engine | See [workflows](/guide/workflows) | Engine-specific |

**Do not** use integration events for request/reply between services, call another service's database from a handler, do I/O inside a saga handler, or catch and swallow exceptions inside handlers to avoid retries.

## Failure behaviour

| Failure | What happens | What you see |
|---|---|---|
| Business transaction rolls back | Outbox rows roll back with it; nothing is sent | No message |
| Database unavailable when publishing | The command fails; nothing is staged | Error to the caller |
| Broker unavailable | Rows stay Ready; the relay backs off and retries | Oldest-outbox-age metric grows |
| Relay crashes after send, before marking sent | The lease expires; the row is resent with the same ID; the consumer drops the duplicate | Duplicate metric |
| Consumer crashes before commit | The broker redelivers; the handler runs again | Retry metric |
| Consumer crashes after commit, before settling | The broker redelivers; the dedupe record is found; settled as a duplicate | Duplicate metric |
| Handler throws a transient error | The route's error policy retries inline or schedules a retry through the store | Retry metric |
| Retries exhausted, unknown contract, access denied, expired | Quarantined with a reason code | Quarantine count; see [quarantine](/guide/durability/quarantine) |

Committed messages are never lost by the framework. Best-effort messages can be lost by design.

## Testing

The test host replaces brokers with the in-memory transport and runs the real pipeline, including the outbox, so you assert on what a use case published or sent.

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

host.Published<OrderPlaced>().Should().ContainSingle(e => e.OrderId == receipt.OrderId);
```

`host.ExecuteAndWaitAsync(...)` waits until every message caused by the action has been handled, including messages that hop through the in-memory transport. `host.StubTransport("payments")` replaces one transport while keeping the others. See [testing](/guide/testing).

## Related

- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Routing](/guide/messaging/routing)
- [Durability: outbox, relay and inbox](/guide/durability/)
- [Idempotency end to end](/guide/durability/idempotency)
- [Transports and capabilities](/guide/transports/)
- [Sagas](/guide/sagas)
