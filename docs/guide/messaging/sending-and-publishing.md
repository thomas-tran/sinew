# Sending and publishing

`IDispatcher` is the one interface you inject to send commands and queries, publish events, schedule messages and stream results. This page describes every member, what it does inside and outside a transaction, and how it fails.

::: info Status
Built today: `PublishAsync` of an `IIntegrationEvent` (see [publishing integration events](/guide/messaging/publishing-integration-events)). The rest of the messaging members on this page (`PublishToTopicAsync`, `BroadcastToInstancesAsync`, `ScheduleAsync`, `RequestAsync`, `AsSystem`, `ForTenant`, remote commands through `SendAsync`, `PublishOptions`) are the planned design and are not on `IDispatcher`. The `IDispatcher` listing below is the planned interface; `PublishAsync(evt, configure, ct)` does not exist yet.
:::

## Quick start

```csharp
public sealed class CheckoutPage(IDispatcher dispatcher)
{
    public async ValueTask<OrderReceipt> PlaceAsync(Guid cartId, Address shipTo, CancellationToken ct)
    {
        // Command with a result: runs in-process, throws on failure
        var receipt = await dispatcher.SendAsync(new PlaceOrder(cartId, shipTo), ct);

        // Query: same method name, different overload
        var status = await dispatcher.SendAsync(new GetOrderStatus(receipt.OrderId), ct);

        return receipt;
    }
}
```

Inside a handler, you publish and send with the same dispatcher:

```csharp
await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
await dispatcher.SendAsync(new AuthorizePayment(order.Id, order.Total), ct);   // remote command
```

## The interface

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
    IDispatcher ForTenant(string tenantId);
}
```

`IDispatcher` is registered as scoped. It carries the current caller (from the entry adapter: HTTP, consumer host, background job or MCP tool) and the current unit of work. Nothing uses `AsyncLocal`.

## Method reference

| Method | Message kinds | Local handler | Remote / durable |
|---|---|---|---|
| `SendAsync` | `ICommand`, `ICommand<T>`, `IQuery<T>`, `object` | Runs the pipeline and returns the result | `ICommand` with no local handler: staged in the outbox for its owner |
| `TrySendAsync` | `ICommand<T>` | Returns `DispatchResult<T>` instead of throwing for expected failures | Not applicable |
| `PublishAsync` | `IEvent`, `IIntegrationEvent` | Runs local `IEvent` handlers | Integration events staged in the outbox |
| `PublishToTopicAsync` | `IIntegrationEvent` | No | Staged with an explicit, governed topic |
| `BroadcastToInstancesAsync` | `IEvent` with `[Message]` | No | Every running instance of this service, at most once |
| `StreamAsync` | `IStreamQuery<T>` | Yields items from the handler | Not applicable |
| `ScheduleAsync` | Any `IMessage` | Delivered later through the durable-local transport | Staged with a due time |
| `CancelScheduledAsync` | — | Cancels a scheduled message | In the current transaction |
| `RequestAsync` | `ICommand<TReply>` | No | Non-durable request over a reply queue; discouraged |
| `AsSystem` | — | Returns a dispatcher that acts as the `System` caller | Same |
| `ForTenant` | — | Returns a dispatcher scoped to a tenant (System callers only) | Same |

### SendAsync

`SendAsync` dispatches to exactly one handler. Analyzer SNW0001 fails the build when a command or query has no handler and is not a remote command; SNW0002 fails it when one has more than one handler.

```csharp
// ICommand<TResult>
OrderReceipt receipt = await dispatcher.SendAsync(new PlaceOrder(cartId, shipTo), ct);

// ICommand (no result)
await dispatcher.SendAsync(new CancelOrder(orderId), ct);

// IQuery<TResult>
ProductDto product = await dispatcher.SendAsync(new GetProduct("SKU-1234"), ct);
```

The typed overloads resolve the generated invoker through a generic static slot, so there is no dictionary lookup and a synchronously completing call allocates nothing.

**`SendAsync(object)`** is for code that only knows the message at runtime, such as a generic job runner or a message replayed from storage. It looks up the invoker in a generated frozen dictionary and returns the boxed result, or `null` for commands without a result.

```csharp
object? result = await dispatcher.SendAsync(message, ct);   // e.g. a message deserialized by an admin tool
```

`SendAsync(object)` throws `ArgumentException` for a type the generator does not know. Prefer the typed overloads everywhere else.

**Failures.** `SendAsync` throws. Expected failures (shed under overload, access denied, validation failed, not found, conflict) throw `DispatchException`, whose `Failure` property holds the `FailureKind` and whose `Problem` property holds a ProblemDetails-compatible object. Exceptions from your handler propagate unchanged, after exception handlers and actions have run (see [middleware](/guide/handlers/middleware)).

**Remote commands.** When an `ICommand` has a stable `[Message]` name, a configured route and no handler in this service, `SendAsync` stages it in the outbox and returns once it is staged. It does not wait for the receiver.

### TrySendAsync

`TrySendAsync` returns a `DispatchResult<TResult>` instead of throwing for expected failures. Use it on hot paths where overload, denial and validation are normal outcomes, so they do not pay for exceptions. The HTTP bindings (`MapCommand`) use it internally.

```csharp
app.MapPost("/checkout/{cartId:guid}", async (Guid cartId, Address shipTo, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.TrySendAsync(new PlaceOrder(cartId, shipTo), ct);

    if (result.IsSuccess)
        return Results.Accepted($"/orders/{result.Value.OrderId}", result.Value);

    return result.Failure switch
    {
        FailureKind.Shed     => Results.Problem(result.Problem),   // 503 with Retry-After
        FailureKind.Denied   => Results.Problem(result.Problem),   // 403
        FailureKind.Invalid  => Results.Problem(result.Problem),   // 400 with field errors
        FailureKind.NotFound => Results.Problem(result.Problem),   // 404 (cart gone)
        FailureKind.Conflict => Results.Problem(result.Problem),   // 409 (idempotency key reused with a different body)
        _                    => Results.Problem(result.Problem),   // 500
    };
});
```

In practice you would write `app.MapCommand<PlaceOrder>("/orders")` and get this mapping for free (see [HTTP](/guide/http)). The switch shows what each kind means.

| `FailureKind` | Produced by | HTTP status in bindings |
|---|---|---|
| `Shed` | Admission: overload, expired deadline, rate limit | 503 or 429, with `Retry-After` |
| `Denied` | Access guard or resource authorizer | 401 or 403 |
| `Invalid` | Validation, or a before hook returning `HookResult.Invalid` | 400 |
| `NotFound` | A before hook returning `HookResult.NotFound` | 404 |
| `Conflict` | Idempotency receipt with a different request hash; optimistic concurrency | 409 |
| `Error` | An unhandled exception in the handler, after exception handlers ran | 500 |

`OperationCanceledException` for your own `ct` is still thrown; it is not a dispatch failure.

### PublishAsync

`PublishAsync` behaves differently for local and integration events. See [messaging overview](/guide/messaging/#what-publishasync-does) for the full comparison. In short:

- `IEvent`: runs local handlers in-process, using the event's publish strategy.
- `IIntegrationEvent`: stages one outbox row; every subscriber receives it through the transport after commit.
- Best-effort integration event: sent directly (after commit when inside a unit of work).

```csharp
// Local event: the email and loyalty handlers in this service react
await dispatcher.PublishAsync(new CartAbandoned(cart.Id, cart.CustomerId), ct);

// Integration event: staged, sent after commit to Kafka "orders"
await dispatcher.PublishAsync(new OrderCancelled(order.Id, "CustomerRequest"), ct);
```

#### PublishOptions

The overload with `Action<PublishOptions>` sets per-publish metadata.

```csharp
await dispatcher.PublishAsync(
    new PriceChanged(sku, region: "au", category: "electronics", price: 1299m),
    o =>
    {
        o.OrderingKey = sku;                              // overrides [OrderingKey] and global rules
        o.ExpiresIn   = TimeSpan.FromMinutes(30);         // flash-sale price: useless after the sale
        o.Headers["x-channel"] = "flash-sale";            // custom header, propagated if allowlisted
    },
    ct);
```

| Option | Type | Default | Applies to | Effect |
|---|---|---|---|---|
| `OrderingKey` | `string?` | From `[OrderingKey]`, then `o.Ordering` rules | Integration events; events on ordered local queues | Messages with the same key are processed one at a time, in order. See [partitioning](/guide/messaging/partitioning) |
| `Topic` | `string?` | Resolved from `[Topic]`, if any | Integration events | Explicit topic; must match a declared pattern. Same as `PublishToTopicAsync` |
| `ExpiresIn` | `TimeSpan?` | From `[Expires]`, otherwise never | Durable deliveries | Expired messages are quarantined, not handled |
| `Headers` | `IDictionary<string,string>` | Empty | All | Extra envelope headers. Reserved names (CloudEvents attributes, `traceparent`) are rejected |
| `DeliverAt` | `DateTimeOffset?` | `null` (now) | Durable deliveries | Delays delivery. Unlike `ScheduleAsync`, returns no ID and cannot be cancelled |

Options that cannot apply to the event are rejected with `ArgumentException` rather than ignored. For example, `Topic` on a local `IEvent`, or `DeliverAt` on an event whose handlers all run inline.

### PublishToTopicAsync

Publishes an integration event to a topic chosen at runtime. The topic must match a pattern declared with `o.Topics.Allow(...)`; otherwise the publish fails with `FailureKind.Invalid` and analyzer SNW0303 warns at build time when the topic is a literal that can never match.

```csharp
o.Topics.Allow("pricing.{region}.*");

await dispatcher.PublishToTopicAsync("pricing.au.flash-sale", priceChanged, ct);
```

The resolved topic is stored on the outbox row, so topic publishes are as durable as any other integration event. See [topics and broadcast](/guide/messaging/topics-and-broadcast).

### BroadcastToInstancesAsync

Sends a control message to every running instance of this service, for example to evict a cache after a price change commits.

```csharp
[Message("catalog.invalidate-price-cache", Version = 1)]
public sealed record InvalidatePriceCache(string Sku) : IEvent;

await dispatcher.BroadcastToInstancesAsync(new InvalidatePriceCache(sku), ct);
```

Delivery to each instance is **at most once**: an instance that is starting, restarting or disconnected misses the message. Caches it invalidates must also have a TTL as a backstop. See [topics and broadcast](/guide/messaging/topics-and-broadcast#broadcast-to-all-instances).

### StreamAsync

Returns `IAsyncEnumerable<TItem>` from an `IStreamQueryHandler`. Streams are in-process only; to expose one over HTTP use `MapStream`. See [streaming](/guide/handlers/streaming).

```csharp
await foreach (var token in dispatcher.StreamAsync(new AskShoppingAssistant("Which laptops ship today?"), ct))
    await response.WriteAsync(token, ct);
```

### ScheduleAsync and CancelScheduledAsync

Stage a message with a due time and get a `ScheduledMessageId` you can store and cancel later.

```csharp
ScheduledMessageId id = await dispatcher.ScheduleAsync(new SendCartReminder(cart.Id), TimeSpan.FromHours(1), ct);
cart.ReminderId = id;

// Later, in the same store's transaction
await dispatcher.CancelScheduledAsync(cart.ReminderId, ct);
```

See [scheduling](/guide/messaging/scheduling) for recurring messages, expiry and how native broker scheduling is used.

### RequestAsync

Sends a command to another service and waits for its reply over a non-durable reply queue. It exists to migrate code from Wolverine's remote `InvokeAsync` and MassTransit's request client. Prefer HTTP, gRPC or a saga. See [request/reply](/guide/messaging/request-reply).

### AsSystem

`AsSystem(reason)` returns a dispatcher that dispatches as the `System` caller instead of the current one. Use it when a handler must do something the original caller is not allowed to do, as part of a process the system owns.

```csharp
public sealed class ExpireStaleCarts(CartDb db, IDispatcher dispatcher) : IEventHandler<CartAbandoned>
{
    public async ValueTask HandleAsync(CartAbandoned evt, CancellationToken ct)
    {
        // The shopper may not release stock holds directly; the system may.
        await dispatcher.AsSystem("release holds for abandoned cart")
                        .SendAsync(new ReleaseCartHolds(evt.CartId), ct);
    }
}
```

Rules:

- The target route must accept `System` callers in its `[Access(Callers = ...)]`. Internal routes accept in-process callers, including `System`.
- Every `AsSystem` dispatch is audited with the reason, the original caller and the route.
- The reason is required and must not be empty. Write it for the auditor, not for yourself.
- Nested dispatches from the elevated handler stay `System`; the original caller is kept for audit only.

Background jobs that start without any caller use `CallerContext.System("job-name")` at the entry point instead. A job that dispatches with no caller set is denied.

### ForTenant

`ForTenant(tenantId)` returns a dispatcher scoped to one tenant. It is limited to `System` callers and is audited. Use it for operator jobs that work across tenants, never to let a user act in another tenant.

```csharp
foreach (var seller in await catalog.ListActiveAsync(ct))
{
    await dispatcher.AsSystem("nightly best-seller rebuild")
                    .ForTenant(seller.TenantId)
                    .SendAsync(new RebuildBestSellers(), ct);
}
```

Calling `ForTenant` on a dispatcher whose caller is not `System` throws `DispatchException` with `FailureKind.Denied`. See [multi-tenancy](/guide/multi-tenancy).

## Inside and outside a transaction

Where you call `PublishAsync`, `SendAsync` (remote) or `ScheduleAsync` decides whether the message is atomic with your writes.

| Called from | Outbox row is written | Atomic with your writes | Analyzer |
|---|---|---|---|
| A `[Transactional]` command handler | In the unit of work's transaction | Yes | — |
| A consumer handler (integration event or remote command) | In the consumer's transaction, with the dedupe record | Yes | — |
| A saga handler (`Send`, `Publish`, `Schedule`) | With the saga state | Yes | — |
| A non-transactional handler, hosted service, controller or job | In its own short transaction, immediately | No | SNW0202 (info) |

SNW0202 is informational because publishing outside a transaction is sometimes correct: a background job that publishes a daily summary has no writes to be atomic with. It is a bug when the code also writes business data:

```csharp
// SNW0202: integration event published outside a transactional route
public sealed class ShipOrderHandler(ShippingDb db, IDispatcher dispatcher) : ICommandHandler<ShipOrder>
{
    public async ValueTask HandleAsync(ShipOrder cmd, CancellationToken ct)
    {
        await dispatcher.PublishAsync(new OrderShipped(cmd.OrderId), ct);   // committed now
        db.Shipments.Add(new Shipment(cmd.OrderId));
        await db.SaveChangesAsync(ct);                                      // may fail: event already out
    }
}
```

If `SaveChangesAsync` fails, the platform believes the order shipped. The code fix adds `[Transactional]` to the command, removes the `SaveChangesAsync` call and lets the unit of work commit both.

## Choosing between SendAsync, PublishAsync and the rest

| Situation | Use |
|---|---|
| You need a result now | `SendAsync` (or `TrySendAsync` on hot paths) |
| One other service must do one thing | `SendAsync` with a remote command |
| Others may react; you do not care who | `PublishAsync` |
| Only some subscribers care, by a value in the message | `[Topic]` template with `PublishAsync` |
| The destination is known only at runtime | `PublishToTopicAsync` |
| Every instance of this service must react | `BroadcastToInstancesAsync` |
| Later, possibly cancelled | `ScheduleAsync` |

## Failure behaviour

| Failure | `SendAsync` | `TrySendAsync` | `PublishAsync` (integration) |
|---|---|---|---|
| Overload, rate limit, expired deadline | Throws `DispatchException` (`Shed`) | `Failure = Shed` | Not applicable: admission runs on the outer dispatch, not on staging |
| Access denied | Throws (`Denied`) | `Failure = Denied` | Not applicable |
| Validation | Throws (`Invalid`) | `Failure = Invalid` | Not applicable |
| Undeclared runtime topic | — | — | Throws (`Invalid`) |
| Database unavailable | Throws the store exception | `Failure = Error` | Throws; nothing staged |
| Broker unavailable | Not affected: rows wait in the outbox | Not affected | Not affected |

The last row is the point of the outbox: a broker outage delays messages but never fails the business transaction.

## Testing

Use `FakeDispatcher` to unit test a handler without a host, and the test host to run the full pipeline.

```csharp
[Fact]
public async Task Cancelling_an_order_publishes_OrderCancelled()
{
    var fake = new FakeDispatcher();
    var handler = new CancelOrderHandler(db, fake);

    await handler.HandleAsync(new CancelOrder(orderId), CancellationToken.None);

    fake.Published.OfType<OrderCancelled>().Should().ContainSingle(e => e.OrderId == orderId);
}

[Fact]
public async Task Placing_an_order_sends_nothing_when_validation_fails()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

    var result = await host.TrySendAsync(new PlaceOrder(Guid.Empty, shipTo), caller: TestCaller.User(customerId));

    result.Failure.Should().Be(FailureKind.Invalid);
    host.Published<OrderPlaced>().Should().BeEmpty();
}
```

`AsSystem` and `ForTenant` can be exercised with `TestCaller.System("job")` and `TestCaller.Tenant("seller-42")`. See [testing](/guide/testing).

## Related

- [Messaging overview](/guide/messaging/)
- [Handlers](/guide/handlers/)
- [Routing](/guide/messaging/routing)
- [Scheduling](/guide/messaging/scheduling)
- [Access and caller identity](/guide/security/access)
- [HTTP bindings](/guide/http)
