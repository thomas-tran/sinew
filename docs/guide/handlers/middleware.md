# Middleware

Middleware is code that runs around or beside handlers: timing, caching, auditing, loading and checking data before a handler runs, pushing notifications after a commit, or turning an exception into a fallback result. Sinew has one middleware model for every route, local or messaging, with a small set of interfaces for each job. The source generator weaves middleware into each route at build time, so a route pays only for the middleware that applies to it, and the manifest records exactly what that is.

## Quick start

A behavior that times every command and query:

```csharp
public sealed class Timing<TMessage, TResult>(ILogger<Timing<TMessage, TResult>> log)
    : IBehavior<TMessage, TResult>
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await next.InvokeAsync(message, ct);
        }
        finally
        {
            log.LogDebug("{Message} took {Ms} ms", typeof(TMessage).Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

builder.Services.AddSinew(o => o.Behaviors.Add(typeof(Timing<,>), order: 100));
```

`next` is a small struct rather than a delegate, so calling the rest of the pipeline allocates nothing. Call `next.InvokeAsync(message, ct)` at most once; not calling it short-circuits the route.

A before hook that rejects cancelling a shipped order:

```csharp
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

The hook needs no registration. The generator finds it and adds it to the `CancelOrder` route.

## The middleware kinds

| Kind | Interface | When it runs | E-commerce use |
|---|---|---|---|
| Behavior | `IBehavior<TMessage, TResult>` | Around everything after it; can short-circuit | Response caching for `GetProduct`, timing, feature flags |
| Before hook | `IBeforeHandler<TMessage>` | Before the handler, inside the transaction | Reject `CancelOrder` once shipped; check the cart is still open |
| After hook | `IAfterHandler<TMessage, TResult>` | After the handler, before commit | Write an audit row in the same transaction |
| After-commit hook | `IAfterCommit<TMessage, TResult>` | After commit and outbox hand-off | Push order status over SignalR; evict caches |
| Finally hook | `IFinallyHandler<TMessage>` | Always, success or failure | Release a distributed lock |
| Exception handler | `IExceptionHandler<TMessage, TResult, TException>` | On a matching exception; may return a fallback result | Carrier timeout returns a flat-rate shipping quote |
| Exception action | `IExceptionAction<TMessage, TException>` | On a matching exception; side effect only, then rethrows | Page the payments on-call |
| Stream behavior | `IStreamBehavior<TQuery, TItem>` | Around a streamed query | Token budget on the shopping assistant |
| Publish strategy | `[PublishStrategy]`, `IEventPublisher` | How local event handlers run | Run cache-warming handlers in parallel |

Stream behaviors are covered in [streaming](/guide/handlers/streaming) and publish strategies in [events](/guide/handlers/events). Validation and access checks are fixed pipeline stages, not middleware you write; see [validation](/guide/handlers/validation) and [access](/guide/security/access).

## The pipeline

Every route runs the same fixed stages. Behaviors go in stage 7; hooks and exception handling live inside the unit of work in stage 8.

```text
 1  Telemetry               skipped when no listener is attached
 2  Admission               deadlines, concurrency limit, priority shedding
 3  Access guard            policy, caller kinds
 4  Rate limit
 5  Validation              IValidator<T>, DataAnnotations
 6  Resource authorization  IResourceAuthorizer<T>
 7  Behaviors               ascending Order; lower runs outside higher
 8  Unit of work
      begin transaction (if [Transactional])
      idempotency reservation (if [Idempotent])
      before hooks          ascending [Order]; first non-Continue result stops
      handler
      after hooks           ascending [Order]
      save and commit       business rows + receipt + outbox + dedupe record
    on exception:
      roll back
      exception actions     every matching action runs
      exception handlers    most specific exception type wins; may return a fallback
    after-commit hooks      only when the commit succeeded
    finally hooks           always; receive the exception that escaped, or null
```

Two consequences to remember:

- **Behaviors see the final outcome.** If an exception handler returns a fallback, behaviors receive it as a normal result. If the unit of work threw, behaviors see the exception.
- **Before hooks run inside the transaction.** A check like "is the order still unshipped" reads the same snapshot that the handler writes to.

## Behaviors

A behavior receives the message and a `Next<TMessage, TResult>` continuation. Call `next` to continue, or return without calling it to short-circuit.

### Short-circuit: response caching

```csharp
public interface ICacheableQuery { string CacheKey { get; } TimeSpan CacheFor { get; } }

public sealed record GetProduct(string Sku) : IQuery<ProductDto>, ICacheableQuery
{
    public string CacheKey => $"product:{Sku}";
    public TimeSpan CacheFor => TimeSpan.FromMinutes(5);
}

// Woven only into routes whose message implements ICacheableQuery
public sealed class ResponseCache<TMessage, TResult>(HybridCache cache) : IBehavior<TMessage, TResult>
    where TMessage : ICacheableQuery
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) =>
        cache.GetOrCreateAsync(
            message.CacheKey,
            (message, next),
            static (state, token) => state.next.InvokeAsync(state.message, token),
            new HybridCacheEntryOptions { Expiration = message.CacheFor },
            cancellationToken: ct);
}
```

### Feature flags

Which behaviors a route has is fixed at build time. What a behavior does can depend on runtime state:

```csharp
public sealed class FraudCheck<TMessage, TResult>(IFeatureManager features, IFraudService fraud, ICallerContext caller)
    : IBehavior<TMessage, TResult> where TMessage : IHasOrderTotal
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        if (await features.IsEnabledAsync("fraud-check") &&
            await fraud.IsSuspiciousAsync(caller.UserId, message.Total, ct))
            throw new FraudSuspectedException(caller.UserId);

        return await next.InvokeAsync(message, ct);
    }
}
```

### Behavior rules

- **Call `next` at most once.** For retries use [error handling](/guide/handlers/error-handling), which starts a fresh unit of work for each attempt.
- **Do not catch and swallow exceptions** from `next` to hide failures. Use an exception handler, which is visible in the manifest.
- **Pass `ct` through.** The continuation is a struct; a behavior that completes synchronously allocates nothing (design target: ≤ 120 ns added for three behaviors).

## Hooks

### Before hooks and `HookResult`

A before hook returns a `HookResult`:

| Result | Effect |
|---|---|
| `HookResult.Continue` | Run the next before hook, then the handler |
| `HookResult.Stop(result)` | Skip the handler and return `result` (use `null` for commands without a result) |
| `HookResult.NotFound(detail)` | Skip the handler; the target does not exist |
| `HookResult.Invalid(detail)` or `Invalid(errors)` | Skip the handler; the request is invalid in the current state |
| `HookResult.Forbidden(detail)` | Skip the handler; the caller may not act on this resource |

`Stop` is useful for idempotent shortcuts:

```csharp
public sealed class SkipAlreadyCancelled(OrdersDb db) : IBeforeHandler<CancelOrder>
{
    public async ValueTask<HookResult> BeforeAsync(CancelOrder cmd, CancellationToken ct) =>
        await db.Orders.AnyAsync(o => o.Id == cmd.OrderId && o.Status == OrderStatus.Cancelled, ct)
            ? HookResult.Stop(null)        // already done: succeed without running the handler
            : HookResult.Continue;
}
```

### How hook results map to callers

| Result | HTTP binding | `TrySendAsync` | `SendAsync` | Message route | Transaction |
|---|---|---|---|---|---|
| `Stop(result)` | 200, or 202 for `MapCommand`, with `result` | `IsSuccess`, `Value = result` | Returns `result` | Processed and settled | Commits |
| `NotFound` | 404 ProblemDetails | `FailureKind.NotFound` | Throws `DispatchException` | Quarantined, reason `NotFound` | Rolls back |
| `Invalid` | 400 validation ProblemDetails | `FailureKind.Invalid` | Throws `DispatchException` | Quarantined, reason `Invalid` | Rolls back |
| `Forbidden` | 403 ProblemDetails | `FailureKind.Denied` | Throws `DispatchException` | Quarantined, reason `Forbidden` | Rolls back |

On message routes these results are permanent failures, so they are quarantined without retries. On an ordered route the route's poison policy then decides whether the key stays parked. `DispatchException` carries `Failure` (the `FailureKind`) and `Problem` (ProblemDetails-compatible).

### After hooks

After hooks run after the handler and before commit, inside the transaction. Writes they make commit with the handler's writes.

```csharp
public interface IAuditable { Guid AuditSubjectId { get; } }

public sealed class WriteAuditRecord<TMessage, TResult>(OrdersDb db, ICallerContext caller)
    : IAfterHandler<TMessage, TResult> where TMessage : IAuditable
{
    public ValueTask AfterAsync(TMessage message, TResult result, CancellationToken ct)
    {
        db.AuditLog.Add(new AuditEntry(typeof(TMessage).Name, message.AuditSubjectId, caller.UserId, DateTimeOffset.UtcNow));
        return ValueTask.CompletedTask;
    }
}
```

### After-commit hooks

After-commit hooks run once the transaction has committed and outgoing messages are handed to the outbox relay. A failure is logged and never rolls anything back, because nothing can be rolled back.

```csharp
public sealed class PushOrderStatus(IHubContext<OrderStatusHub> hub, ICallerContext caller)
    : IAfterCommit<PlaceOrder, OrderReceipt>
{
    public async ValueTask AfterCommitAsync(PlaceOrder cmd, OrderReceipt receipt, CancellationToken ct) =>
        await hub.Clients.User(caller.UserId!).SendAsync("orderPlaced", receipt.OrderId, ct);
}
```

Analyzer SNW0403 fails the build if an after-commit hook writes through `IUnitOfWork` or the transactional `DbContext`, because that transaction is already closed. Move the write to an after hook, or publish an event.

Use after-commit hooks for best-effort side effects only: UI pushes, cache eviction. Anything that must happen belongs in an integration event, which is durable.

### Finally hooks

Finally hooks always run, after after-commit hooks on success, or after exception handling on failure. They receive the exception that escaped the unit of work, or `null` if it succeeded or an exception handler returned a fallback.

```csharp
public sealed class ReleaseSkuLock(IDistributedLockProvider locks, IMessageContext context)
    : IFinallyHandler<RebalanceStockBuckets>
{
    public async ValueTask FinallyAsync(RebalanceStockBuckets cmd, Exception? exception, CancellationToken ct) =>
        await locks.ReleaseAsync($"sku:{cmd.Sku}", owner: context.MessageId.ToString(), ct);
}
```

### Ordering hooks

Hooks of the same kind run in ascending `[Order(n)]` (default 0), then by full type name. `explain` prints the order.

```csharp
[Order(-100)]   // check existence before any other before hook loads data
public sealed class OrderMustExist(OrdersDb db) : IBeforeHandler<CancelOrder> { /* ... */ }
```

## Exception handlers and actions

### Exception handlers: fallback results

An exception handler runs when the unit of work throws a matching exception, after rollback. It returns either `ExceptionHandling<TResult>.Handled(result)`, which becomes the route's result, or `ExceptionHandling<TResult>.Rethrow`.

```csharp
public sealed record QuoteShipping(Guid CartId, Address ShipTo) : IQuery<ShippingQuote>;

public sealed class FlatRateWhenCarrierTimesOut(IShippingRates rates)
    : IExceptionHandler<QuoteShipping, ShippingQuote, TimeoutRejectedException>
{
    public ValueTask<ExceptionHandling<ShippingQuote>> HandleAsync(
        QuoteShipping query, TimeoutRejectedException exception, CancellationToken ct) =>
        ValueTask.FromResult(ExceptionHandling<ShippingQuote>.Handled(
            new ShippingQuote(rates.FlatRate(query.ShipTo.Country), IsEstimate: true)));
}
```

When several handlers match, the one for the most specific exception type runs. A handler for `Exception` is a catch-all; use it sparingly.

On a message route, an exception handler that returns `Handled` makes the attempt a success: the message is settled and the error policy does not run. That is rarely what you want for messages. Prefer error policies there.

### Exception actions: side effects

An exception action runs for every matching exception, then the exception continues. Use it for alerts and metrics.

```csharp
public sealed class PagePaymentsOnCall(IPager pager, IMessageContext context)
    : IExceptionAction<AuthorizePayment, GatewayUnavailableException>
{
    public async ValueTask ExecuteAsync(AuthorizePayment cmd, GatewayUnavailableException ex, CancellationToken ct)
    {
        if (context.Attempt >= 3)    // page only after the retries have failed a few times
            await pager.TriggerAsync("payments-gateway", $"Gateway down for order {cmd.OrderId}", ct);
    }
}
```

Exception actions run on every failed attempt. Use `IMessageContext.Attempt` to avoid paging on the first blip.

## Applying middleware

Hooks, exception handlers and exception actions apply to the message in their type arguments: a closed hook (`IBeforeHandler<CancelOrder>`) applies to that message, and a generic hook applies to every message that satisfies its constraints. They are discovered by the generator and need no registration.

Behaviors are applied in four ways. All four are resolved at build time.

| How | Syntax | Applies to |
|---|---|---|
| Generic constraint | `class Audit<TMessage, TResult> : IBehavior<...> where TMessage : IAuditable` | Every route whose message satisfies the constraint, combined with one of the ways below |
| Attribute | `[Use(typeof(FraudCheck<,>))]` on a message or handler | That route |
| Namespace or assembly | `[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "Shop.Orders.*", Order = 200)]` | Every route whose message is in a matching namespace |
| Global | `o.Behaviors.Add(typeof(Timing<,>), order: 100)` | Every route |

A behavior applied globally but constrained to `ICacheableQuery` is woven only into cacheable queries. Constraints filter; the four ways select. A route where the constraints do not match simply does not get the behavior, with no runtime check.

```csharp
// Message-level opt-in
[Use(typeof(FraudCheck<,>), Order = 300)]
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>, IHasOrderTotal;

// Every route in the Orders namespace gets tenant auditing
[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "Shop.Orders.*", Order = 200)]
```

### Ordering

1. Fixed stages 1 to 6 always run first, in the order shown in [the pipeline](#the-pipeline).
2. Behaviors run in ascending `Order`. Lower runs further out: `Timing` at 100 wraps `TenantAudit` at 200, which wraps `FraudCheck` at 300.
3. Ties are broken by source: global, then assembly, then attribute; then by full type name.
4. The unit of work, hooks and the handler run inside the innermost behavior.

The default `Order` is 0. Leave gaps (100, 200, 300) so later behaviors can slot in.

::: info Migrating from MediatR
With `Sinew.Compat.MediatR`, behaviors registered through the compatibility layer keep MediatR's registration order. Native behaviors use `Order`. See [migrating from MediatR](/introduction/from-mediatr).
:::

## Seeing the pipeline: manifest and `explain`

Each route's pipeline is recorded in the manifest, so a pull request that removes auditing from a route shows up in the manifest diff. To see a route's pipeline locally:

```bash
dotnet sinew explain PlaceOrder
```

```text
Route       PlaceOrder -> OrderReceipt  (Shop.Orders)
Handler     Shop.Orders.PlaceOrderHandler (scoped)
Access      policy Orders.Place; callers User, Service
Binding     HTTP POST /orders
Delivery    local, transactional, idempotent (window 24:00:00)

Pipeline
  1  Telemetry               sample 1.0
  2  Admission               priority Critical
  3  Access guard            Orders.Place
  4  Rate limit              per-user 5/s
  5  Validation              DataAnnotations (3 rules), PlaceOrderValidator
  6  Resource authorization  none
  7  Behaviors
       100  Timing<,>        global
       200  TenantAudit<,>   assembly, Namespace "Shop.Orders.*"
       300  FraudCheck<,>    [Use] on PlaceOrder
  8  Unit of work            PostgreSql
       before      CartMustBeOpen
       handler     PlaceOrderHandler
       after       WriteAuditRecord<,>
       commit      business, receipt, outbox
       on error    actions: none; handlers: none
       after commit PushOrderStatus
       finally     none

Outgoing    OrderPlaced -> orders.order-placed -> events (Kafka), key OrderId
```

## Equivalents in MediatR and Wolverine

| Sinew | MediatR | Wolverine |
|---|---|---|
| `IBehavior<TMessage, TResult>` | `IPipelineBehavior<TRequest, TResponse>` | Middleware (`Before`/`After` methods, or `IMiddleware` frames) |
| `IBeforeHandler<TMessage>` | `IRequestPreProcessor<TRequest>` | `Before`, `Load`, `Validate` methods |
| `IAfterHandler<TMessage, TResult>` | `IRequestPostProcessor<TRequest, TResponse>` | `After` method |
| `IAfterCommit<TMessage, TResult>` | None | `AfterCommit` |
| `IFinallyHandler<TMessage>` | None | `Finally` method |
| `IExceptionHandler<TMessage, TResult, TException>` | `IRequestExceptionHandler<TRequest, TResponse, TException>` | Error policies; HTTP `OnException` |
| `IExceptionAction<TMessage, TException>` | `IRequestExceptionAction<TRequest, TException>` | None |
| `IStreamBehavior<TQuery, TItem>` | `IStreamPipelineBehavior<TRequest, TResponse>` | None |
| `[PublishStrategy]`, `IEventPublisher` | `INotificationPublisher` | None (no strategy choice) |
| `HookResult.NotFound` from a before hook | None | `[Entity]` loading with 404 |
| Generic constraint filtering | Open generics, filtered at runtime | Not filtered by message type |

Differences that matter in practice: MediatR resolves behaviors at runtime from DI, so a missing registration silently removes a behavior. Wolverine weaves middleware into generated code, at runtime or ahead of time, and applies `Before` methods regardless of message type. Sinew weaves at build time, filters by constraint, and records the result in the manifest. There is no `[Entity]` attribute loader; a before hook returning `NotFound` covers the same need.

## Failure behaviour

| Where the exception is thrown | Effect |
|---|---|
| Behavior, before `next` | Unit of work never starts; exception reaches the caller or error policy |
| Before hook, handler, after hook, commit | Rollback, then exception actions, then exception handlers |
| After-commit hook | Logged; result still returned; nothing rolled back |
| Finally hook | Logged; does not replace the original outcome |
| Exception action | Logged; the original exception continues |

## Testing

```csharp
[Fact]
public async Task Cancelling_a_shipped_order_returns_400()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var orderId = await SeedShippedOrderAsync(host);

    var result = await host.TrySendAsync(new CancelOrder(orderId), caller: TestCaller.User(customerId));

    result.Failure.Should().Be(FailureKind.Invalid);
}

[Fact]
public async Task Hook_unit_test()
{
    var hook = new OnlyCancelUnshippedOrders(OrdersDbWith(OrderStatus.Shipped, orderId));

    var outcome = await hook.BeforeAsync(new CancelOrder(orderId), CancellationToken.None);

    outcome.Should().BeEquivalentTo(HookResult.Invalid("Shipped orders are returned, not cancelled"));
}
```

Middleware classes are plain classes, so you can unit-test them with a hand-written `next`. The test host runs the generated pipeline, so it also proves the middleware is woven into the route.

## Related

- [Handlers](/guide/handlers/)
- [Validation](/guide/handlers/validation)
- [Error handling](/guide/handlers/error-handling)
- [Streaming](/guide/handlers/streaming)
- [Manifest and CI gate](/guide/security/manifest)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline)
