# Handlers

A handler is the class that does the work for a message. You implement one interface per message, take your dependencies through the constructor, and the source generator does the rest: it finds the handler, registers it in DI and writes the code that calls it. There is no registration and no assembly scanning.

This page covers the handler interfaces, discovery, DI lifetimes and scopes, cancellation, `IMessageContext`, pure handlers, polymorphic and open-generic handlers, what the generated code looks like, and the analyzers that check handlers at build time.

## Quick start

```csharp
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

public sealed class GetProductHandler(CatalogDb db) : IQueryHandler<GetProduct, ProductDto>
{
    public async ValueTask<ProductDto> HandleAsync(GetProduct query, CancellationToken ct) =>
        await db.Products
            .Where(p => p.Sku == query.Sku)
            .Select(p => new ProductDto(p.Sku, p.Name, p.Price))
            .SingleAsync(ct);
}
```

```csharp
// Program.cs
builder.Services.AddSinew();

// Anywhere
public sealed class ProductPage(IDispatcher dispatcher)
{
    public ValueTask<ProductDto> Load(string sku, CancellationToken ct) =>
        dispatcher.SendAsync(new GetProduct(sku), ct);
}
```

## Handler interfaces

| Interface | Message | Returns | Handlers per message |
|---|---|---|---|
| `ICommandHandler<TCommand>` | `ICommand` | `ValueTask` | Exactly one |
| `ICommandHandler<TCommand, TResult>` | `ICommand<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IQueryHandler<TQuery, TResult>` | `IQuery<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IEventHandler<TEvent>` | `IEvent`, `IIntegrationEvent` | `ValueTask` | Zero or more |
| `IStreamQueryHandler<TQuery, TItem>` | `IStreamQuery<TItem>` | `IAsyncEnumerable<TItem>` | Exactly one |
| `IBatchHandler<TEvent>` | `IEvent`, `IIntegrationEvent` | `ValueTask` (takes `ReadOnlyMemory<TEvent>`) | Zero or more |

Sagas use `Saga<TState>` with synchronous `Handle` methods instead; see [sagas](/guide/sagas).

### Command handlers

```csharp
public sealed class AddToCartHandler(CartDb db) : ICommandHandler<AddToCart>
{
    public async ValueTask HandleAsync(AddToCart cmd, CancellationToken ct)
    {
        var cart = await db.Carts.FindAsync([cmd.CartId], ct) ?? Cart.Create(cmd.CartId);
        cart.Add(cmd.Sku, cmd.Quantity);
    }
}

public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}
```

On a `[Transactional]` route the handler does not call `SaveChangesAsync`. The unit-of-work stage saves and commits after the handler returns, together with the idempotency receipt and the outbox row for `OrderPlaced`. See [durability](/guide/durability/).

### Event handlers

The same interface handles local events and integration events. Inventory's consumer of `OrderPlaced` looks exactly like a local event handler:

```csharp
public sealed class ReserveStock(InventoryDb db, IDispatcher dispatcher) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        foreach (var line in evt.Lines)
        {
            var updated = await db.Stock
                .Where(s => s.Sku == line.Sku && s.Available >= line.Quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Available, x => x.Available - line.Quantity), ct);

            if (updated == 0)
            {
                await dispatcher.PublishAsync(new StockReservationFailed(evt.OrderId, line.Sku), ct);
                return;
            }
        }
        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

How events fan out, and how handlers are isolated from each other, is covered in [events](/guide/handlers/events).

### Handler rules

- **A handler class may implement several handler interfaces**, for example a projection that handles `OrderPlaced`, `OrderConfirmed` and `OrderShipped`. Each interface is a separate route with its own pipeline.
- **Handlers must be non-abstract, non-generic (unless open-generic, below) and have one public constructor.**
- **Do not catch and swallow exceptions to avoid retries.** Let them propagate; [error handling](/guide/handlers/error-handling) decides what happens.
- **Do not call another service's database.** Publish an event or send a command.

## Discovery

The source generator runs during build. For every project that references `Sinew`, it:

1. Finds every class that implements a handler, hook, behavior, validator or upcaster interface.
2. Matches each handler to its message and checks the rules (one handler per command, a handler for every query).
3. Emits a module: a DI registration method plus a closed invoker per route.
4. Embeds the route list, access levels, schemas and pipelines in the assembly as the manifest.

Each project gets a module named after its assembly, for example `AddOrdersModule()` for `Shop.Orders`. The host's `AddSinew()` call is itself generated and calls the modules of every referenced project, so a host with three feature projects needs one line. Tests can start a single module: `TestHost.StartAsync(s => s.AddOrdersModule())`.

To pick a different module name, add `[assembly: SinewModule("Checkout")]`, which produces `AddCheckoutModule()`.

There is no runtime discovery. A handler in an assembly that is not referenced at build time does not exist for the dispatcher. That is what makes Native AOT and trimming work, and it means a handler cannot be added by dropping a DLL into a folder.

## DI lifetimes and scopes

| Item | Registered as |
|---|---|
| Handlers with constructor parameters | Scoped |
| Handlers with no constructor parameters | Singleton |
| Behaviors, hooks, validators | Scoped (singleton when they have no constructor parameters) |
| `IDispatcher` | Scoped |
| `ICallerContext`, `IMessageContext` | Scoped |

**The handler runs in the caller's DI scope.** Sinew does not create a scope per dispatch. In an ASP.NET Core request, the handler shares the request's scope, so it receives the same `OrdersDb` instance as the endpoint and any other handler dispatched in that request. Nested dispatch (`SendAsync` from inside a handler) shares the scope too.

Where the framework is the caller, it creates the scope:

| Entry | Scope |
|---|---|
| HTTP binding (`MapCommand`, `MapQuery`) | The request scope |
| Consumer host | One scope per message, or one per batch for batch handlers |
| Durable or buffered local queue | One scope per message |
| Recurring and scheduled messages | One scope per execution |
| Background job you write | Yours: create a scope with `IServiceScopeFactory` and set a system caller |

```csharp
public sealed class NightlyStockAudit(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>().AsSystem("nightly-stock-audit");
        await dispatcher.SendAsync(new AuditStockLevels(), ct);
    }
}
```

::: warning
Because handlers share the caller's scope, a scoped `DbContext` is shared too. Do not run two dispatches concurrently in one scope (for example `Task.WhenAll` over several `SendAsync` calls). EF Core contexts are not thread-safe. The parallel event publish strategy avoids this by giving each handler its own scope; see [events](/guide/handlers/events).
:::

## Cancellation

Every handler receives a `CancellationToken`. Pass it to every async call. The token is cancelled when:

| Entry | Token cancels when |
|---|---|
| HTTP | The client disconnects, or the caller's deadline passes |
| Nested dispatch | The parent's token cancels (the remaining deadline is inherited) |
| Consumer host | The host shuts down, the message's lease is lost, or `[Timeout]` elapses |
| Local queue | The host shuts down or `[Timeout]` elapses |

Durable messages never inherit a request's deadline. A shopper's HTTP request timing out does not cancel the delivery of `OrderPlaced`. Message types that really expire declare `[Expires(Seconds = 300)]`.

A cancelled handler on a message route counts as a transient failure: the transaction rolls back and the error policy decides whether to retry. A handler that ignores its token keeps running; the framework cannot abort it, and on a consumer the lease may expire and the message be redelivered.

## IMessageContext

Inject `IMessageContext` to read metadata about the message being handled:

| Property | Type | Local dispatch | Message from a transport |
|---|---|---|---|
| `MessageId` | `Guid` (UUIDv7) | New per dispatch | Assigned when staged; same on every attempt |
| `CorrelationId` | `Guid` | Inherited from the caller, or new | From the envelope |
| `CausationId` | `Guid?` | The parent message's ID | From the envelope |
| `Tenant` | `string?` | From `ICallerContext` | From the envelope, validated |
| `Attempt` | `int` | 1 | 1, 2, 3... |
| `IdempotencyKey` | `string` | Derived from message ID and handler | Same on every attempt |
| `Headers` | `IReadOnlyDictionary<string, string>` | Empty | Envelope headers (allowlisted) |
| `ReceivedAt` | `DateTimeOffset` | Dispatch time | Time the consumer received it |
| `Transport` | `string?` | `null` | Transport name, for example `"commands"` |

The most important property is `IdempotencyKey`. Pass it to any downstream call that accepts one, so a retried handler does not charge a card twice:

```csharp
public sealed class AuthorizePaymentHandler(IPaymentGateway gateway, IMessageContext message, IDispatcher dispatcher)
    : ICommandHandler<AuthorizePayment>
{
    public async ValueTask HandleAsync(AuthorizePayment cmd, CancellationToken ct)
    {
        var auth = await gateway.AuthorizeAsync(cmd.OrderId, cmd.Amount, message.IdempotencyKey, ct);
        await dispatcher.PublishAsync(new PaymentAuthorized(cmd.OrderId, auth.Id), ct);
    }
}
```

Analyzer SNW0204 warns when a handler on a durable route calls `HttpClient` without passing the key. Who is calling is a separate concern: inject `ICallerContext` for the user, service, agent or system identity. See [access](/guide/security/access).

## Pure handlers

Instead of injecting `IDispatcher`, a command handler can return the messages it wants to send together with its result. This keeps handlers free of side effects, so unit tests need no fakes.

```csharp
public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller)
    : IPureCommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<Handled<OrderReceipt>> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        return Handled.With(new OrderReceipt(order.Id))
            .Publish(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total));
    }
}
```

For commands with no result, implement `IPureCommandHandler<TCommand>` and return `Handled.Empty.Publish(...)` or `.Send(...)`.

The returned messages are staged exactly as `PublishAsync` and `SendAsync` would stage them: into the outbox on a transactional route, committed with the business data. Callers still receive an `OrderReceipt`; `Handled<T>` never leaks out of the pipeline.

```csharp
[Fact]
public async Task Placing_an_order_publishes_OrderPlaced()
{
    var handler = new PlaceOrderHandler(db, carts, TestCaller.User(customerId));

    var handled = await handler.HandleAsync(new PlaceOrder(cartId, shipTo), CancellationToken.None);

    handled.Published.OfType<OrderPlaced>().Should().ContainSingle();
}
```

Pure handlers are optional. Pick one style per team; mixing them in one service makes code review harder.

## Polymorphic handlers

A handler for an interface or base type handles every concrete message that implements it. The generator expands it at build time over the message types the compilation knows about, so there is no runtime type check.

```csharp
public interface IOrderEvent : IIntegrationEvent { Guid OrderId { get; } }

// One handler for OrderPlaced, OrderConfirmed, OrderCancelled, OrderShipped
public sealed class OrderTimelineProjection(OrdersReadDb db) : IEventHandler<IOrderEvent>
{
    public async ValueTask HandleAsync(IOrderEvent evt, CancellationToken ct) =>
        await db.Timeline.AddAsync(new TimelineEntry(evt.OrderId, evt.GetType().Name, DateTimeOffset.UtcNow), ct);
}
```

For commands and queries, a polymorphic handler counts as the handler for every matching type. If a concrete handler also exists for one of them, that message has two handlers and fails SNW0002.

## Open-generic handlers

An open-generic handler is closed over every matching message type at build time:

```csharp
public sealed record GetById<TEntity>(Guid Id) : IQuery<TEntity?> where TEntity : class, IEntity;

public sealed class GetByIdHandler<TEntity>(ShopDb db) : IQueryHandler<GetById<TEntity>, TEntity?>
    where TEntity : class, IEntity
{
    public async ValueTask<TEntity?> HandleAsync(GetById<TEntity> query, CancellationToken ct) =>
        await db.Set<TEntity>().FindAsync([query.Id], ct);
}

// Usage: the generator sees GetById<Product> and GetById<Order> and emits a route for each
var product = await dispatcher.SendAsync(new GetById<Product>(productId), ct);
```

The generator closes the handler over each constructed message type it finds in the compilation (call sites, other handlers, generic constraints). A closed type it never sees, for example one built with reflection at runtime, has no route: `SendAsync(object)` throws `InvalidOperationException` naming the type.

## What the generator emits

You never edit generated code, but you can read it. Set `<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>` and look under `obj/Generated`. A simplified excerpt for `PlaceOrder`:

```csharp
// <auto-generated/> Illustrative only: internal names and shapes are not a public API.
file static class PlaceOrder_Route
{
    public static ValueTask<OrderReceipt> InvokeAsync(PlaceOrder message, IServiceProvider services, CancellationToken ct)
    {
        // Stages 1-6 (telemetry, admission, access, rate limit, validation, resource authorization) elided

        var timing = services.GetRequiredService<Timing<PlaceOrder, OrderReceipt>>();
        return timing.HandleAsync(message, new Next1(services).Invoke, ct);
    }

    private readonly struct Next1(IServiceProvider services)
    {
        public ValueTask<OrderReceipt> Invoke(PlaceOrder message, CancellationToken ct) =>
            UnitOfWorkStage.RunAsync(services, message, static (s, m, c) =>
                s.GetRequiredService<PlaceOrderHandler>().HandleAsync(m, c), ct);
    }
}
```

Points to notice:

- Each route is straight-line code. Only behaviors whose constraints match `PlaceOrder` appear.
- The continuation is a struct, so a call that completes synchronously allocates nothing (design target: ≤ 50 ns added with no behaviors).
- `SendAsync<PlaceOrder, OrderReceipt>` reaches this method through a generic static slot, not a dictionary lookup.

See [source generator design](/design/source-generator) for details.

## Analyzers

| ID | Severity | Rule | Code fix |
|---|---|---|---|
| SNW0001 | Error | A command, query or stream query has no handler | Generate a handler stub |
| SNW0002 | Error | A command or query has more than one handler | None |
| SNW0201 | Warning | Blocking on async (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) in a handler | Convert to `await` |

SNW0001 does not fire for remote commands (a `[Message]` name, routed to a transport), events (zero handlers is valid), or upcaster source types.

```csharp
// SNW0201: blocks a thread-pool thread and can deadlock under load
var cart = carts.GetAsync(cmd.CartId, ct).Result;

// Fixed
var cart = await carts.GetAsync(cmd.CartId, ct);
```

The full list is in the [analyzer reference](/reference/analyzers).

## Failure behaviour

- An exception from a local dispatch propagates to the caller of `SendAsync`. On a transactional route, the transaction rolls back first. `TrySendAsync` returns a `DispatchResult<T>` instead of throwing for expected failures (shed, denied, invalid, not found, conflict).
- An exception from a handler on a message route rolls back the handler's transaction, including its dedupe record, and the error policy decides: retry, schedule, quarantine. See [error handling](/guide/handlers/error-handling).
- `SendAsync(object)` with a type that has no route throws `InvalidOperationException`.

## Testing

```csharp
[Fact]
public async Task GetProduct_returns_the_product()
{
    await using var host = await TestHost.StartAsync(s => s.AddCatalogModule());

    var product = await host.SendAsync(new GetProduct("SKU-123"));

    product.Name.Should().Be("Espresso machine");
}
```

The test host runs the real pipeline (access, validation, behaviors, unit of work) with the in-memory store and transport. For a handler with no pipeline involvement, construct it directly and pass a `FakeDispatcher`:

```csharp
var dispatcher = new FakeDispatcher();
var handler = new ReserveStock(inventoryDb, dispatcher);

await handler.HandleAsync(orderPlaced, CancellationToken.None);

dispatcher.Published.OfType<StockReserved>().Should().ContainSingle();
```

See [testing](/guide/testing).

## Related

- [Messages](/guide/messages)
- [Events](/guide/handlers/events)
- [Middleware](/guide/handlers/middleware)
- [Error handling](/guide/handlers/error-handling)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline)
- [Migrating from MediatR](/introduction/from-mediatr)
