# Scheduling

Scheduling sends a message later: a cart reminder in one hour, a payment retry in five minutes, a best-seller rebuild every 15 minutes. Scheduled messages are outbox rows with a due time, so scheduling and cancelling commit atomically with your business data. This page also covers recurring (cron) messages and message expiry.

## Quick start

```csharp
// When the shopper adds the first item: remind them in one hour
public sealed class AddToCartHandler(CartDb db, IDispatcher dispatcher) : ICommandHandler<AddToCart>
{
    public async ValueTask HandleAsync(AddToCart cmd, CancellationToken ct)
    {
        var cart = await db.Carts.FindAsync([cmd.CartId], ct) ?? Cart.Create(cmd.CartId, cmd.CustomerId);
        cart.Add(cmd.Sku, cmd.Quantity);

        if (cart.ReminderId is null)
            cart.ReminderId = await dispatcher.ScheduleAsync(new SendCartReminder(cart.Id), TimeSpan.FromHours(1), ct);
    }
}

// When the order is placed: cancel the reminder, in the same transaction as the order
public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        if (cart.ReminderId is { } reminder)
            await dispatcher.CancelScheduledAsync(reminder, ct);

        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}

// Recurring, once per due time across the cluster
builder.Services.AddSinew(o =>
{
    o.Recurring<RebuildBestSellers>("0 */15 * * * *", overlap: Overlap.Skip, missed: Missed.RunOnce);
});
```

If the order transaction rolls back, the cancellation rolls back with it and the shopper still gets the reminder. If it commits, the reminder never fires. There is no window where one happened without the other.

::: warning Same store
`CancelScheduledAsync` is atomic only with the transaction of the store that holds the scheduled row. In this example the cart and orders modules share one message store (a modular monolith). If Cart and Orders are separate services with separate stores, cancel from a Cart handler that consumes `OrderPlaced` (or a `CartCheckedOut` event) instead, and accept that the reminder can fire in the short gap before that handler runs. Make `SendCartReminder`'s handler check the cart's state before it sends anything.
:::

## How it works

1. `ScheduleAsync` writes an outbox row with a `due_at` time and returns its `ScheduledMessageId`. Inside a unit of work it commits with your data; outside one it commits immediately in its own transaction.
2. The relay ignores the row until it is due. Due rows are grouped in time buckets, so the relay does not scan every future row.
3. When the row is due (or, on transports with native scheduling, shortly before), the relay sends it.
4. The receiving handler runs like any other durable message: dedupe record, retries, quarantine.

`CancelScheduledAsync` deletes the row if it has not been sent. If it has already been handed to the broker's native scheduler, the framework cancels it there when the broker supports cancellation, and always records a cancellation marker that the consumer checks, so a cancelled message is dropped even if the broker delivers it.

Scheduled local messages (a local command such as `SendCartReminder` handled in the same service) are delivered through the durable-local transport, so they survive restarts too.

## Scheduling a message

```csharp
// After a delay
ScheduledMessageId id = await dispatcher.ScheduleAsync(new SendCartReminder(cartId), TimeSpan.FromHours(1), ct);

// At a point in time
ScheduledMessageId id = await dispatcher.ScheduleAsync(
    new ReleaseStock(orderId), DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(2), ct);
```

| Behaviour | Detail |
|---|---|
| Message kinds | Any `IMessage`: local commands, remote commands, integration events |
| Due time in the past | Delivered as soon as possible |
| Maximum delay | Unbounded in the store; the broker's own limit only affects when the native hand-off happens |
| Precision | Seconds, not milliseconds. The relay polls due buckets; a message can arrive up to a few seconds after its due time |
| Caller when it runs | `Workload` (the consumer host), with the original caller kept for audit, like any durable message |
| Tenant | Captured when scheduled and carried in the envelope |
| Ordering key | Applied when the message is delivered; it waits behind earlier messages for its key |
| Message ID | Assigned at scheduling time; stable across retries |

`PublishOptions.DeliverAt` also delays a publish, but returns no ID, so the message cannot be cancelled. Use `ScheduleAsync` whenever you might need to cancel.

### Storing the ID

`ScheduledMessageId` is a small value type that serializes to a string. Store it with the entity it belongs to (`cart.ReminderId` above) so the code that cancels it can find it. Operators can also list and cancel scheduled messages:

```bash
dotnet sinew schedule list --message SendCartReminder --due-before 2026-12-06T00:00:00Z
dotnet sinew schedule cancel 01937a2e-5b1c-7c2a-9f4e-3d2a1b0c9e8f
```

## Cancelling

```csharp
await dispatcher.CancelScheduledAsync(cart.ReminderId, ct);
```

| Situation | Result |
|---|---|
| Not yet due | Row deleted in the current transaction |
| Handed to the broker's native scheduler | Cancelled at the broker if supported; a cancellation marker makes the consumer drop it otherwise |
| Already delivered or already cancelled | No-op; no exception |
| Transaction rolls back | The cancellation rolls back too |

Because cancelling a delivered message is a no-op, the receiving handler must still make sense when it runs. A reminder handler should check that the cart is still open; a payment-timeout handler should check the order is still unpaid.

## Native broker scheduling or the store

The store is always the record of a scheduled message. Native broker scheduling is an optimisation for the last hop.

| Transport | Native delayed delivery | How the framework uses it |
|---|---|---|
| Azure Service Bus | Scheduled messages | Hands off rows due within the hand-off window; cancels with the broker's sequence number |
| RabbitMQ quorum queues (4.4+) | Native delayed messages | Hands off rows due within the hand-off window; no broker cancel, so the consumer drops cancelled IDs |
| RabbitMQ classic queues | None (the delayed-message plugin is archived) | Store only |
| Kafka | None | Store only |
| Amazon SQS | Delay up to 15 minutes | Hands off rows due within the delay limit |
| Database queues | Due time column | Store only (the queue is the store) |

```csharp
o.Scheduling.NativeHandoffWindow = TimeSpan.FromMinutes(5);   // default
```

Rows due further away than the window, or than the broker's maximum delay, stay in the store until they are within range. A long delay therefore never depends on the broker keeping a message for days. Setting the window to `TimeSpan.Zero` disables native hand-off and keeps everything in the store.

Retries scheduled by error actions (`ThenSchedule`) use the same mechanism.

## Recurring messages

```csharp
o.Recurring<RebuildBestSellers>("0 */15 * * * *", overlap: Overlap.Skip, missed: Missed.RunOnce);
```

A recurring message is dispatched **once per due time across the whole cluster**, however many instances run. At each due time, instances compete for a lease on the schedule; the winner dispatches the message and records the run.

```csharp
public sealed record RebuildBestSellers : ICommand;

public sealed class RebuildBestSellersHandler(CatalogDb db) : ICommandHandler<RebuildBestSellers>
{
    public async ValueTask HandleAsync(RebuildBestSellers cmd, CancellationToken ct)
    {
        // aggregate the last 24 hours of OrderConfirmed into the best-seller table
    }
}
```

The message runs as the `System` caller (`CallerContext.System("recurring:RebuildBestSellers")`), so the route must accept `System` callers. Internal routes do.

### Cron expressions

Expressions have six fields, seconds first: `second minute hour day-of-month month day-of-week`. They are evaluated in UTC.

| Expression | Runs |
|---|---|
| `0 */15 * * * *` | Every 15 minutes, on the minute |
| `0 0 2 * * *` | Daily at 02:00 UTC |
| `0 30 9 * * MON-FRI` | Weekdays at 09:30 UTC |
| `0 0 0 1 * *` | Midnight UTC on the first of each month |

### Overlap

What happens when a run is still in progress at the next due time:

| Value | Behaviour |
|---|---|
| `Overlap.Skip` (default) | The new run is skipped and recorded as skipped |
| `Overlap.Allow` | The new run starts alongside the old one; use only for idempotent, independent work |

### Missed runs

What happens to due times that passed while no instance was running (a deployment, an outage):

| Value | Behaviour |
|---|---|
| `Missed.RunOnce` (default) | One catch-up run when the cluster comes back, however many due times were missed |
| `Missed.Skip` | No catch-up; wait for the next due time |

### Operator controls

Operators can pause, resume or trigger a recurring message through an audited, access-controlled API. The CLI wraps it:

```bash
dotnet sinew schedule pause RebuildBestSellers --reason "search reindex in progress"
dotnet sinew schedule resume RebuildBestSellers
dotnet sinew schedule trigger RebuildBestSellers --reason "verify after hotfix"
```

Every action records the operator, the reason and the time. Pausing survives restarts; due times that pass while paused are skipped, not caught up.

## Expiry

Some messages are worthless after a while: a flash-sale price hold, a "your cart is waiting" reminder two days late. Declare it, and the framework quarantines expired messages instead of handling them.

```csharp
[Expires(Seconds = 300)]                       // the hold is valid for five minutes
public sealed record HoldFlashSalePrice(Guid CartId, string Sku, decimal Price) : ICommand;

// Per publish
await dispatcher.PublishAsync(priceChanged, o => o.ExpiresIn = TimeSpan.FromMinutes(30), ct);
```

| Rule | Detail |
|---|---|
| Clock starts | When the message is staged (or, for a scheduled message, at its due time) |
| Envelope | An absolute expiry time travels as a CloudEvents extension |
| Checked | By the relay before sending, and by the consumer host before running the handler |
| Expired message | Quarantined with reason `Expired`, never discarded silently |
| Retries | A message that expires while waiting for a retry is quarantined at its next attempt |
| Precedence | `PublishOptions.ExpiresIn` overrides `[Expires]` |
| Broker TTL | Not set by default, because a broker would drop or dead-letter the message outside the quarantine record |

Expiry is the only way a durable message stops being delivered because of time. Durable messages never inherit the request's deadline: dropping `OrderPlaced` because an HTTP request timed out would lose an order. See [messaging overview](/guide/messaging/#durable).

::: tip
Compare clocks: expiry uses the sender's and receiver's wall clocks. Keep hosts on NTP, and do not use expiry windows shorter than a few seconds.
:::

## Options

| Option | Default | Effect |
|---|---|---|
| `o.Scheduling.NativeHandoffWindow` | 5 minutes | How long before its due time a message is handed to a broker's native scheduler |
| `o.Recurring<T>(cron, overlap, missed)` | `Overlap.Skip`, `Missed.RunOnce` | Recurring message |
| `[Expires(Seconds = n)]` | No expiry | Message expiry |
| `PublishOptions.ExpiresIn` | From `[Expires]` | Per-publish expiry |
| `PublishOptions.DeliverAt` | Now | Non-cancellable delayed publish |

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Instance crashes with messages due | Another instance's relay sends them; due rows are not lost |
| Broker down at due time | Rows stay Ready; sent late when the broker returns |
| Relay behind | Messages arrive late, never early |
| Two instances reach a recurring due time | One wins the lease; the other does nothing |
| Recurring run fails | Normal error policy for the command; the next due time runs regardless |
| Cancelled message delivered by a native scheduler | Dropped by the consumer using the cancellation marker |
| Message expired | Quarantined with reason `Expired` |

Delivery time is "no earlier than due". Plan for lateness during outages.

## Testing

The test host runs scheduled and recurring messages on a fake `TimeProvider`. Nothing waits for real time.

```csharp
[Fact]
public async Task Shopper_is_reminded_after_one_hour_unless_they_check_out()
{
    await using var host = await TestHost.StartAsync(s => s.AddShopModules());

    await host.SendAsync(new AddToCart(cartId, customerId, "SKU-1", 1), caller: TestCaller.User(customerId));
    host.Scheduled<SendCartReminder>().Should().ContainSingle(m => m.CartId == cartId);

    host.Time.Advance(TimeSpan.FromMinutes(59));
    emails.Sent.Should().BeEmpty();

    host.Time.Advance(TimeSpan.FromMinutes(1));
    await host.ExecuteAndWaitAsync(() => ValueTask.CompletedTask);
    emails.Sent.Should().ContainSingle();
}

[Fact]
public async Task Placing_the_order_cancels_the_reminder()
{
    await using var host = await TestHost.StartAsync(s => s.AddShopModules());

    await host.SendAsync(new AddToCart(cartId, customerId, "SKU-1", 1), caller: TestCaller.User(customerId));
    await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

    host.Time.Advance(TimeSpan.FromHours(2));
    await host.ExecuteAndWaitAsync(() => ValueTask.CompletedTask);

    emails.Sent.Should().BeEmpty();
}
```

In your own handler code, inject `TimeProvider` rather than calling `DateTimeOffset.UtcNow`, so the same fake clock drives both. `FakeDispatcher.Scheduled` records scheduled messages with their delay or due time for unit tests without a host.

## Related

- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Error handling and scheduled retries](/guide/handlers/error-handling)
- [Sagas: timeouts](/guide/sagas#timeouts)
- [Durability](/guide/durability/)
- [Scheduling design](/design/scheduling)
- [Testing](/guide/testing)
