# Events

An event records that something happened. Sinew has two kinds: **local events** (`IEvent`), which stay inside the process and run their handlers in the publisher's call, and **integration events** (`IIntegrationEvent`), which go through the outbox to other services and run each handler as an independent consumer. Both use `IEventHandler<TEvent>` and `dispatcher.PublishAsync`, so moving an event from one kind to the other does not change handler code.

## Quick start

```csharp
// Local: other parts of the Cart service react in the same call
public sealed record CartAbandoned(Guid CartId, Guid CustomerId) : IEvent;

public sealed class ScheduleCartReminder(IDispatcher dispatcher, CartDb db) : IEventHandler<CartAbandoned>
{
    public async ValueTask HandleAsync(CartAbandoned evt, CancellationToken ct)
    {
        var id = await dispatcher.ScheduleAsync(new SendCartReminder(evt.CartId), TimeSpan.FromHours(1), ct);
        (await db.Carts.FindAsync([evt.CartId], ct))!.ReminderId = id;
    }
}

// Integration: other services react after the order commits
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;

// Publishing is the same call for both
await dispatcher.PublishAsync(new CartAbandoned(cart.Id, cart.CustomerId), ct);
await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
```

## Local events and integration events

| | Local event (`IEvent`) | Integration event (`IIntegrationEvent`) |
|---|---|---|
| Reaches | Handlers in this process | Handlers in any service, including this one |
| `[Message]` name | Not needed | Required (SNW0102) |
| When handlers run | Inside `PublishAsync`, before it returns | After the publisher's transaction commits |
| Transaction | Sequential handlers join the publisher's unit of work | Each handler has its own transaction with its own dedupe record |
| A handler fails | The exception reaches the publisher; the unit of work rolls back | Only that handler retries; others are unaffected |
| Delivery | In-process call | At least once, effects deduplicated |
| Handler order | Deterministic (sequential) or none (parallel) | None between handlers; per key within one handler |
| Typical use | Keep a read model in step, schedule follow-up work, split a large handler | Tell Inventory, Payments, Shipping and Loyalty about an order |

### Choosing

Use a **local event** when the reaction must succeed or fail with the publishing command, and lives in the same service and database. A `CartItemAdded` event that updates the cart's cached totals in the same transaction is a good fit.

Use an **integration event** when the reaction belongs to another service, or when it should not be able to fail the publisher. Sending the order confirmation email is a good example even inside the Orders service: if the email provider is down, the order must still be placed.

If you are unsure, prefer the integration event. A local event that calls an external system turns that system's outage into your outage.

::: tip
An integration event whose handlers are all in the publishing service does not need a broker. With no matching route, it is delivered through the durable-local transport: it still goes through the outbox, survives restarts, and gets per-handler retries.
:::

## Local events

### What happens on `PublishAsync`

1. The dispatcher looks up the generated handler list for the event type (built at compile time, including polymorphic and open-generic handlers).
2. It runs the handlers with the event's publish strategy, by default one after another.
3. `PublishAsync` returns when all handlers have finished, or throws if a handler failed.

Local events have no outbox, no retries and no dedupe. If the process crashes halfway, the handlers that already ran are rolled back with the publisher's transaction (when they wrote through it); nothing remembers to run the rest.

### Zero handlers

Publishing a local event with no handlers is valid and does nothing, as long as a caller is set. This lets one module publish `CartAbandoned` before any other module reacts to it. A publish with no caller fails with `no-caller-context` whether or not anything listens.

### Restricting who may publish

`[Access]` on an event type applies to its route in the same way as on a command: callers whose kind is not allowed, or that the policy refuses, get a `Denied` failure and no handler runs. An event with no `[Access]` is internal and needs only a caller.

### Nested events

A local event handler may publish further events or send commands. They run in the same scope, with the same caller and the same unit of work. Keep chains short: an event that triggers an event that triggers a command is hard to follow in a stack trace. `dotnet sinew explain CartAbandoned` lists the handlers that each event reaches.

## Publish strategies

The publish strategy decides how a local event's handlers run. Set it per event with `[PublishStrategy]`:

```csharp
[PublishStrategy(PublishStrategy.Parallel)]
public sealed record OrderReceiptViewed(Guid OrderId, Guid CustomerId) : IEvent;
```

| Strategy | Runs handlers | On failure | DI scope and unit of work | MediatR equivalent |
|---|---|---|---|---|
| `Sequential` (default) | One at a time, in a deterministic order | Stops at the first exception and rethrows it | The publisher's scope and unit of work | `ForeachAwaitPublisher` |
| `Parallel` | All at once | Waits for all, then throws an `AggregateException` if any failed | A child scope per handler; does not join the unit of work | `TaskWhenAllPublisher` |
| Custom `IEventPublisher` | However you decide | However you decide | As for `Parallel` unless you run handlers in order | Custom `INotificationPublisher` |

Change the default for the whole service in code:

```csharp
builder.Services.AddSinew(o => o.Events.DefaultPublishStrategy = PublishStrategy.Sequential);
```

### Sequential

Sequential is the default because it is the safest: handlers share the publisher's `DbContext` and transaction, so their writes commit or roll back together with the command.

```csharp
public sealed record CartItemAdded(Guid CartId, string Sku, int Quantity) : IEvent;

public sealed class RecalculateCartTotals(CartDb db, IPriceCache prices) : IEventHandler<CartItemAdded>
{
    public async ValueTask HandleAsync(CartItemAdded evt, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == evt.CartId, ct);
        cart.Total = cart.Lines.Sum(l => prices.Get(l.Sku) * l.Quantity);
        // No SaveChangesAsync: the AddToCart unit of work commits this
    }
}
```

### Parallel

Parallel runs handlers concurrently, so total time is the slowest handler instead of the sum. Each handler gets its own DI scope, because scoped services such as `DbContext` are not thread-safe. As a result, parallel handlers **do not** join the publisher's transaction.

```csharp
[PublishStrategy(PublishStrategy.Parallel)]
public sealed record ProductPageRendered(string Sku, Guid? UserId) : IEvent;

public sealed class WarmRecommendations(IRecommendationCache cache) : IEventHandler<ProductPageRendered>
{
    public ValueTask HandleAsync(ProductPageRendered evt, CancellationToken ct) => cache.WarmAsync(evt.Sku, ct);
}

public sealed class TrackRecentlyViewed(IRecentlyViewedStore store) : IEventHandler<ProductPageRendered>
{
    public ValueTask HandleAsync(ProductPageRendered evt, CancellationToken ct) =>
        evt.UserId is { } user ? store.AddAsync(user, evt.Sku, ct) : ValueTask.CompletedTask;
}
```

Use parallel for independent, read-mostly or cache-warming work. If a parallel handler needs to write durably, it is usually an integration event in disguise.

### Custom publishers

Implement `IEventPublisher` to control execution yourself. It receives the handlers as `EventHandlerExecutor` values, already resolved for this event type, in their deterministic order.

```csharp
// Run every handler even if one fails; log failures instead of throwing.
public sealed class ContinueOnErrorPublisher(ILogger<ContinueOnErrorPublisher> log) : IEventPublisher
{
    public async ValueTask PublishAsync(IReadOnlyList<EventHandlerExecutor> handlers, IEvent evt, CancellationToken ct)
    {
        foreach (var handler in handlers)
        {
            try
            {
                await handler.InvokeAsync(evt, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Handler {Handler} failed for {Event}", handler.HandlerType.Name, evt.GetType().Name);
            }
        }
    }
}
```

Apply it to one event or to the whole service:

```csharp
[PublishStrategy(Publisher = typeof(ContinueOnErrorPublisher))]
public sealed record SearchQueryLogged(string Query, int ResultCount) : IEvent;

builder.Services.AddSinew(o => o.Events.UsePublisher<ContinueOnErrorPublisher>());
```

A custom publisher that runs handlers one at a time on the calling thread keeps the publisher's scope and unit of work. One that runs them concurrently must not share scoped services; call `EventHandlerExecutor.InvokeInNewScopeAsync(evt, ct)`, which runs the handler in a child scope.

::: warning
Swallowing exceptions in a publisher hides failures from the caller and from retries. Only do it for events whose handlers are truly optional, and always log.
:::

Publish strategies apply only to local events. Integration event handlers are always independent consumers.

## Integration events

### Publishing

`PublishAsync` with an integration event stages an outbox row. On a `[Transactional]` route, that row commits with your business data, so `OrderPlaced` exists if and only if the order exists. Outside a transactional route the row is written in its own transaction: durable, but not atomic with your writes. Analyzer SNW0202 flags this case.

After commit, the relay moves the row to the transport chosen by [routing](/guide/messaging/routing). Publish options such as an explicit ordering key, a topic or a delivery time are covered in [sending and publishing](/guide/messaging/sending-and-publishing).

### Handler isolation

When an integration event has several handlers, each handler is an independent consumer with its own:

- subscription (consumer group, Service Bus subscription or queue binding, depending on the transport);
- dedupe record, keyed by tenant, handler and message ID;
- transaction;
- attempt count, retries and error policy;
- quarantine entry if it fails for good.

```csharp
// Shipping service: two handlers for the same event
public sealed class CreateShipment(ShippingDb db) : IEventHandler<OrderConfirmed>
{
    public async ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct) =>
        await db.Shipments.AddAsync(Shipment.For(evt.OrderId), ct);
}

public sealed class SendConfirmationEmail(IEmailSender email, IMessageContext message) : IEventHandler<OrderConfirmed>
{
    public ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct) =>
        email.SendOrderConfirmedAsync(evt.OrderId, idempotencyKey: message.IdempotencyKey, ct);
}
```

If the email provider is down, `SendConfirmationEmail` retries on its own schedule. `CreateShipment` has already committed and is never re-run. This is the difference from MediatR, where all notification handlers run in one call and one failure fails them all. Wolverine reaches the same behaviour with its `Separated` mode.

### Handlers in the publishing service

An integration event handler in the same service as the publisher is still a consumer. It runs after the publisher commits, through the event's route or, if no route matches, through the durable-local transport. It never runs inline inside `PublishAsync`. The checkout saga in the Orders service receives `OrderPlaced` this way.

### Local handling first, integration later

A common evolution: `LoyaltyPointsEarned` starts as a local event in a modular monolith, then the Loyalty module moves to its own service. Because both kinds use `IEventHandler<T>`:

1. Change `IEvent` to `IIntegrationEvent` and add `[Message("loyalty.points-earned", Version = 1)]`.
2. Add a route if the handler moves out of the process.
3. The handler class does not change.

The behaviour does change (after-commit, retries, at-least-once), so review handlers for idempotency when you make the switch.

## Ordering of handlers

| Situation | Order |
|---|---|
| Local, sequential | Deterministic: ascending `[Order(n)]` on the handler class (default 0), then by full type name. Shown by `explain` and in the manifest |
| Local, parallel | None |
| Integration, between handlers | None. Each handler consumes independently and may run at a different time |
| Integration, within one handler | Per ordering key when the event has one. See [partitioning](/guide/messaging/partitioning) |

```csharp
[Order(-10)]   // runs before handlers with the default order
public sealed class ValidateCartStillOpen(CartDb db) : IEventHandler<CartItemAdded> { /* ... */ }
```

Relying on order between handlers is a design smell. If handler B needs handler A's result, either merge them, or have A publish a second event that B handles. For integration events there is no order to rely on: the shipment may be created before or after the email is sent.

## Failure behaviour

| Event kind | Failure | Result |
|---|---|---|
| Local, sequential | Handler throws | Remaining handlers skipped; exception reaches the publisher; publisher's transaction rolls back |
| Local, parallel | One or more handlers throw | All handlers finish; `AggregateException` reaches the publisher; parallel handlers' own writes are not rolled back |
| Integration | Handler throws | That handler's transaction and dedupe record roll back; its error policy retries or quarantines it; other handlers are unaffected |
| Integration | Publisher's transaction rolls back | The outbox row rolls back too; no handler ever sees the event |
| Integration | Event has no subscriber | Nothing happens; the event is still delivered to the transport for future subscribers (unless `BestEffort`) |

## Testing

```csharp
[Fact]
public async Task Abandoned_cart_schedules_a_reminder()
{
    await using var host = await TestHost.StartAsync(s => s.AddCartModule());

    await host.ExecuteAndWaitAsync(() => host.PublishAsync(new CartAbandoned(cartId, customerId)));

    host.Scheduled<SendCartReminder>().Should().ContainSingle(m => m.CartId == cartId);
}

[Fact]
public async Task Email_failure_does_not_rerun_shipment_creation()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddShippingModule();
        s.AddSingleton<IEmailSender>(new FailingEmailSender());
    });

    await host.DeliverAsync(new OrderConfirmed(orderId));

    host.Services.GetRequiredService<ShippingDb>().Shipments.Should().ContainSingle();
    host.Quarantined().Should().BeEmpty();   // email handler is retrying, not quarantined yet
}
```

`ExecuteAndWaitAsync` returns once every local and in-memory message triggered by the action has been handled, so assertions do not race with background consumers.

## Related

- [Handlers](/guide/handlers/)
- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Local queues](/guide/messaging/local-queues)
- [Durability and the outbox](/guide/durability/)
- [Idempotency](/guide/durability/idempotency)
- [Sagas](/guide/sagas)
