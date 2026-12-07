# Migrating from MediatR

Sinew keeps MediatR's mental model (requests, handlers, notifications, behaviors) and covers every MediatR feature. You can migrate in two moves: first swap the package for `Sinew.Compat.MediatR` so existing code compiles unchanged, then move routes to native interfaces one at a time as you touch them. This page maps every MediatR concept, walks through the migration, shows before-and-after code, and lists the behaviours that differ.

::: info Status
Sinew is a proposed design. The compatibility package and the mappings below are design targets.
:::

## Why teams migrate

- **Licence.** From 13.0.0 (July 2025), MediatR is dual-licensed: RPL-1.5 or a commercial licence. RPL-1.5 requires releasing your own source, so most companies need the commercial licence. A free Community tier covers organisations under US$5M revenue. The alternatives are to pay or to freeze on 12.5.0, the last Apache-2.0 release.
- **Nothing breaks at runtime.** Without a key, MediatR's licence check only logs warnings. Non-compliance shows up in an audit, not in production. So the case for migrating is licence compliance plus what you gain: build-time wiring and Native AOT, access control on every route, and messaging in the same pipeline.
- **AOT and allocations.** MediatR scans assemblies and builds wrappers with reflection. Sinew wires everything at build time; the design target is ≤ 50 ns added and 0 B allocated per warmed local dispatch.

## Two paths

| Path | What you do | When |
|---|---|---|
| Package swap | Replace `MediatR` with `Sinew.Compat.MediatR`, remove assembly scanning, build | First, for every service. Hours, not weeks |
| Native interfaces | Move a route to `ICommand<T>`, `IQueryHandler<,>`, `IDispatcher` and friends; add `[Access]` when you expose it | Route by route, as you change code |

The compatibility package is a migration aid, not a permanent layer. MediatR-shaped types cannot use features MediatR does not have, such as `[Access]`, `[Transactional]`, durable integration events or `TrySendAsync`.

## Concept mapping

Every MediatR feature in version 15, with what compiles under the compatibility package and the native equivalent.

**Messages and handlers**

| MediatR | Compat package | Native Sinew | Notes |
|---|---|---|---|
| `IRequest<TResponse>` | Compiles | `ICommand<TResult>` or `IQuery<TResult>` | Pick by intent: state change or read |
| `IRequest` (void) | Compiles | `ICommand` | |
| `IRequest<Unit>`, `Unit.Value` | Compiles | `ICommand`; handler returns `ValueTask` | `MediatR.Unit` (compat package) and `Sinew.Unit` (the result type of a native command) are different types. Do not mix them in one signature |
| `IRequestHandler<TRequest, TResponse>` | Compiles | `ICommandHandler<TCommand, TResult>` / `IQueryHandler<TQuery, TResult>` | Method is `HandleAsync` returning `ValueTask<T>` |
| `IRequestHandler<TRequest>` | Compiles | `ICommandHandler<TCommand>` | |
| `INotification` | Compiles | `IEvent`; `IIntegrationEvent` if other services must receive it | |
| `INotificationHandler<TNotification>` | Compiles | `IEventHandler<TEvent>` | |
| `IStreamRequest<TResponse>` | Compiles | `IStreamQuery<TItem>` | |
| `IStreamRequestHandler<TRequest, TResponse>` | Compiles | `IStreamQueryHandler<TQuery, TItem>` | |
| Open-generic and constrained generic handlers | Compile | Same; closed at build time over the closed request types written in the project | MediatR closes them when a request is sent. Sinew has no run-time step, so a closed type that is only inferred or written in another project has no route. See [generic handlers](/guide/handlers/#generic-handlers) |
| Polymorphic notification handlers (`INotificationHandler<INotification>`) | Compile | Same; expanded at build time over known message types | Types loaded at runtime are not seen |
| `MediatR.Contracts` (netstandard2.0) | — | `Sinew.Abstractions` (also netstandard2.0) | For contract projects shared with older services |

**Sending and publishing**

| MediatR | Compat package | Native Sinew | Notes |
|---|---|---|---|
| `ISender`, `IPublisher`, `IMediator` | Compile | `IDispatcher` | One interface for everything |
| `Send(request, ct)` | Compiles | `SendAsync(message, ct)` | Returns `ValueTask` / `ValueTask<T>` |
| `Send(object, ct)` | Compiles | `SendAsync(object, ct)` returning `ValueTask<object?>` | Uses a generated frozen dictionary, no reflection |
| `Publish(notification, ct)` | Compiles | `PublishAsync(evt, ct)` | |
| `Publish(object, ct)` | Compiles | `PublishAsync((IEvent)obj, ct)` | Dispatches on the runtime type |
| `CreateStream(request, ct)` | Compiles | `StreamAsync(query, ct)` | |
| `CreateStream(object, ct)` | Compiles | `StreamAsync((IStreamQuery<TItem>)obj, ct)` | |
| — | — | `TrySendAsync` | Returns `DispatchResult<T>` instead of throwing for expected failures |

**Pipeline**

| MediatR | Compat package | Native Sinew | Notes |
|---|---|---|---|
| `IPipelineBehavior<TRequest, TResponse>` | Compiles | `IBehavior<TMessage, TResult>` | Applied at build time; filtered by generic constraints |
| `RequestHandlerDelegate<TResponse>` | Compiles | `Next<TMessage, TResult>` | Native `next` takes the message and token: `next.InvokeAsync(message, ct)` |
| `IStreamPipelineBehavior<TRequest, TResponse>` | Compiles | `IStreamBehavior<TQuery, TItem>` | |
| `IRequestPreProcessor<TRequest>` | Compiles | `IBeforeHandler<TMessage>` | Native hook returns `HookResult` and can stop with `NotFound`, `Invalid` or a result |
| `IRequestPostProcessor<TRequest, TResponse>` | Compiles | `IAfterHandler<TMessage, TResult>` | Runs before commit, inside the transaction |
| `IRequestExceptionHandler<TRequest, TResponse, TException>` | Compiles | `IExceptionHandler<TMessage, TResult, TException>` | `state.SetHandled(r)` becomes `ExceptionHandling<TResult>.Handled(r)` |
| `IRequestExceptionAction<TRequest, TException>` | Compiles | `IExceptionAction<TMessage, TException>` | Side effect, then the exception is rethrown |
| `INotificationPublisher` | Compiles | `IEventPublisher` | `NotificationHandlerExecutor` becomes `EventHandlerExecutor` |
| `ForeachAwaitPublisher` | Compiles | `[PublishStrategy(PublishStrategy.Sequential)]` | Default in both |
| `TaskWhenAllPublisher` | Compiles | `[PublishStrategy(PublishStrategy.Parallel)]` | |
| — | — | `IAfterCommit<,>`, `IFinallyHandler<>` | Not in MediatR |

**Registration and configuration**

| MediatR | Compat package | Native Sinew | Notes |
|---|---|---|---|
| `services.AddMediatR(cfg => ...)` | `o.UseMediatRCompatibility(cfg => ...)` inside `AddSinew` | `services.AddSinew(...)` | |
| `RegisterServicesFromAssembly(...)`, `RegisterServicesFromAssemblyContaining<T>()` | Remove | Remove | The source generator finds handlers at build time |
| `AddBehavior`, `AddOpenBehavior` | Keep, in the same order | `o.Behaviors.Add(typeof(T<,>), order: 100)`, `[assembly: ApplyBehavior(...)]`, `[Use(...)]` | |
| `AddRequestPreProcessor`, `AddRequestPostProcessor`, `AddStreamBehavior`, `AddOpenStreamBehavior` | Remove or keep; discovered either way | Not needed | Hooks and stream behaviors are discovered by the generator |
| `NotificationPublisher`, `NotificationPublisherType` | Keep | `[PublishStrategy]` per event, or `o.Events.DefaultPublishStrategy` | |
| `Lifetime` | Ignored | `[HandlerLifetime]` on a handler class | There is no global setting; see [lifetimes](#lifetimes-and-scopes) |
| `RequestExceptionActionProcessorStrategy` | Default behaviour kept | Exception actions run for exceptions no exception handler handled | Matches MediatR's default |
| `AutoRegisterRequestProcessors`, `TypeEvaluator` | Remove | Not needed | No runtime type evaluation |
| `LicenseKey` | Remove | Not needed | No licence key and no licence logging |

## Step-by-step migration

### 1. Take an inventory

Before you change anything, record what the service uses. These are the places where behaviour can differ.

```bash
# MediatR packages, including transitive ones pulled in by other libraries
dotnet list package --include-transitive | grep -i mediatr

# Registration, behaviors and publisher choice
grep -rn "AddMediatR\|AddOpenBehavior\|AddBehavior\|NotificationPublisher\|LicenseKey" --include=*.cs .

# Places that catch exceptions around Send or Publish
grep -rn "\.Send(\|\.Publish(" --include=*.cs . | wc -l
```

Write down the behavior registration order, the notification publisher, any custom `INotificationPublisher`, any behavior that opens a transaction, and any `catch` blocks around `Send` that expect specific exceptions (for example a FluentValidation `ValidationException`).

### 2. Optionally pin MediatR 12.5.0

If you are on 13.x or later without a licence and the migration will take a while, pin 12.5.0, the last Apache-2.0 release, so you stay compliant in the meantime. MediatR 12.5.0 and 13.x are source-compatible for most code; check the `RequestHandlerDelegate` signature if you call `next(ct)`.

### 3. Swap the package

```xml
<!-- Before -->
<PackageReference Include="MediatR" Version="13.0.0" />
<PackageReference Include="MediatR.Contracts" Version="2.0.1" />

<!-- After -->
<PackageReference Include="Sinew.Compat.MediatR" Version="1.0.0" />
```

**Remove the `MediatR` package reference** (and `MediatR.Contracts`) when you add `Sinew.Compat.MediatR`: the compat package declares the `MediatR` namespace itself, so both together do not compile or load. `Sinew.Compat.MediatR` depends on `Sinew`, which contains the source generator. Every project that contains handlers must reference it (directly or through a project reference that flows the package), so that the generator runs there. Contract-only projects that used `MediatR.Contracts` reference `Sinew.Abstractions` instead.

::: warning One or the other per process
The compatibility package defines the MediatR-shaped types in the `MediatR` namespace, so it cannot be referenced alongside the real MediatR package in the same project or process. Services migrate one at a time; during the migration some services run MediatR 12.5.0 and others run Sinew, which is fine because they do not share in-process types.
:::

### 4. Replace the registration

```csharp
// Before
builder.Services.AddMediatR(cfg =>
{
    cfg.LicenseKey = builder.Configuration["MediatR:LicenseKey"];
    cfg.RegisterServicesFromAssemblyContaining<Program>();
    cfg.AddOpenBehavior(typeof(LoggingBehavior<,>));
    cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
    cfg.AddOpenBehavior(typeof(TransactionBehavior<,>));
    cfg.NotificationPublisherType = typeof(TaskWhenAllPublisher);
});

// After: same behaviors, same order; no scanning and no licence key
builder.Services.AddSinew(o => o.UseMediatRCompatibility(cfg =>
{
    cfg.AddOpenBehavior(typeof(LoggingBehavior<,>));
    cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
    cfg.AddOpenBehavior(typeof(TransactionBehavior<,>));
    cfg.NotificationPublisherType = typeof(TaskWhenAllPublisher);
}));
```

Delete the `MediatR:LicenseKey` secret from configuration and your secret store once the service is deployed.

### 5. Build and fix analyzer findings

The build now reports mistakes that MediatR found at runtime, or never found:

| Finding | Meaning | Typical fix |
|---|---|---|
| SNW0001 | A request has no handler | Add the handler, or delete the unused request (the code fix generates a stub) |
| SNW0002 | A request has more than one handler | MediatR silently used the last registered one; delete the extra handler |
| SNW0201 | Blocking on async (`.Result`, `.Wait()`) in a handler | Convert to `await` (code fix available) |

### 6. Review the behavioural differences

Read [behavioural differences](#behavioural-differences) below and check each one against your inventory from step 1. The ones that most often need a change are behavior order around transactions, the parallel publish strategy's exceptions, and code that injects `IMediator` into singletons.

### 7. Run the tests, then add pipeline tests

Existing unit tests that construct handlers directly keep working. Tests that mock `ISender` or `IMediator` keep working under the compatibility package. Add at least one test per service that runs the real pipeline through `TestHost`, so behavior order, validation and hooks are covered:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
Assert.Single(host.Published<OrderPlaced>());
```

### 8. Move routes to native interfaces

As you change a feature, move it to native interfaces. There is no need to do it all at once; compat and native handlers run side by side through the same dispatcher. When you expose a route over HTTP, a transport or MCP, add `[Access]`; the build fails without it (SNW0101).

### 9. Remove the compatibility package

When no MediatR-shaped types remain, remove `Sinew.Compat.MediatR`, reference `Sinew` directly and replace `UseMediatRCompatibility` with native behavior registration. Run the transitive package check from step 1 again: if another library still pulls in MediatR 13+, it will keep logging licence warnings.

## Before and after

A typical MediatR order feature: a command, a handler that saves and then publishes, a notification with two handlers, two behaviors and a controller.

### Before: MediatR

```csharp
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : IRequest<OrderReceipt>;

public sealed class PlaceOrderHandler(OrdersDb db, IPublisher publisher)
    : IRequestHandler<PlaceOrder, OrderReceipt>
{
    public async Task<OrderReceipt> Handle(PlaceOrder request, CancellationToken cancellationToken)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == request.CartId, cancellationToken);
        var order = Order.Create(cart, request.ShipTo);
        db.Orders.Add(order);
        await db.SaveChangesAsync(cancellationToken);

        // Not atomic with the save: a crash here loses the notification
        await publisher.Publish(new OrderPlacedNotification(order.Id, order.Total), cancellationToken);
        return new OrderReceipt(order.Id);
    }
}

public sealed record OrderPlacedNotification(Guid OrderId, decimal Total) : INotification;

public sealed class SendOrderConfirmationEmail(IEmailSender email) : INotificationHandler<OrderPlacedNotification>
{
    public Task Handle(OrderPlacedNotification n, CancellationToken cancellationToken) =>
        email.SendOrderConfirmationAsync(n.OrderId, cancellationToken);
}

public sealed class AwardLoyaltyPoints(OrdersDb db) : INotificationHandler<OrderPlacedNotification>
{
    public async Task Handle(OrderPlacedNotification n, CancellationToken cancellationToken)
    {
        db.LoyaltyPoints.Add(LoyaltyPoints.For(n.OrderId, n.Total));
        await db.SaveChangesAsync(cancellationToken);
    }
}

public sealed class LoggingBehavior<TRequest, TResponse>(ILogger<LoggingBehavior<TRequest, TResponse>> log)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        log.LogInformation("Handling {Request}", typeof(TRequest).Name);
        return await next();
    }
}

[ApiController, Route("orders")]
public sealed class OrdersController(ISender sender) : ControllerBase
{
    [HttpPost, Authorize(Policy = "Orders.Place")]
    public async Task<ActionResult<OrderReceipt>> Place(PlaceOrder cmd, CancellationToken ct) =>
        Ok(await sender.Send(cmd, ct));
}
```

### After step 4: compiles unchanged

Only the package and the registration changed. The code above builds and runs as is.

### After: native Sinew, direct port

The same behaviour, expressed with native types. The notification stays in-process and handlers run in parallel, as they did with `TaskWhenAllPublisher`.

```csharp
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[PublishStrategy(PublishStrategy.Parallel)]
public sealed record OrderPlacedNotification(Guid OrderId, decimal Total) : IEvent;

public sealed class PlaceOrderHandler(OrdersDb db, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);
        var order = Order.Create(cart, cmd.ShipTo);
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        await dispatcher.PublishAsync(new OrderPlacedNotification(order.Id, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}

public sealed class SendOrderConfirmationEmail(IEmailSender email) : IEventHandler<OrderPlacedNotification>
{
    public async ValueTask HandleAsync(OrderPlacedNotification evt, CancellationToken ct) =>
        await email.SendOrderConfirmationAsync(evt.OrderId, ct);
}

public sealed class Logging<TMessage, TResult>(ILogger<Logging<TMessage, TResult>> log)
    : IBehavior<TMessage, TResult>
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        log.LogInformation("Handling {Message}", typeof(TMessage).Name);
        return next.InvokeAsync(message, ct);
    }
}

// Program.cs
builder.Services.AddSinew(o => o.Behaviors.Add(typeof(Logging<,>), order: 100));
```

The controller can stay and inject `IDispatcher` instead of `ISender`. Note that the logging behavior returns `next(...)` directly instead of awaiting it, which avoids an async state machine when the handler completes synchronously.

### After: native Sinew, using what MediatR could not do

The direct port keeps MediatR's weakness: the save and the publish are not atomic, and a failing email handler fails the request. The idiomatic version fixes both and replaces the controller.

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;

public sealed class PlaceOrderHandler(OrdersDb db, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);
        var order = Order.Create(cart, cmd.ShipTo);
        db.Orders.Add(order);

        // No SaveChangesAsync: the unit of work commits the order, the idempotency receipt
        // and this outbox row in one transaction after the handler returns
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}

// Each handler is an independent durable consumer with its own retries and dedupe record
[LocalQueue("emails", Mode = LocalQueueMode.Durable)]
public sealed class SendOrderConfirmationEmail(IEmailSender email, IMessageContext message) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) =>
        await email.SendOrderConfirmationAsync(evt.OrderId, message.IdempotencyKey, ct);
}

[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16, Mode = LocalQueueMode.Durable)]
public sealed class AwardLoyaltyPoints(OrdersDb db) : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        db.LoyaltyPoints.Add(LoyaltyPoints.For(evt.OrderId, evt.Total));
        return ValueTask.CompletedTask;     // saved and committed with the dedupe record by the framework
    }
}

// Program.cs
builder.Services.AddSinew(o =>
{
    o.UseEntityFrameworkCore<OrdersDb>();
    o.Behaviors.Add(typeof(Logging<,>), order: 100);
});
app.MapCommand<PlaceOrder>("/orders");   // replaces the controller; ProblemDetails on failure
```

What changed:

- The `TransactionBehavior` is gone. `[Transactional]` does the same job in the unit-of-work stage and also covers the outbox and idempotency receipt.
- `OrderPlaced` is staged in the outbox, so it is never lost and never sent for an order that rolled back. It can also reach other services (Inventory) through a route in configuration.
- The email and loyalty handlers run after commit, each with its own retries. A failing email server no longer fails `POST /orders` and never awards points twice.
- `IdempotencyKey` is passed to the email provider so a retried handler does not send a second email.

## Behavioural differences

These are the differences to check during step 6. Each one is deliberate; most remove a class of runtime bug.

### Discovery and registration

| | MediatR | Sinew |
|---|---|---|
| How handlers are found | Assembly scanning at startup | Source generator at build time, per project |
| Missing handler | `InvalidOperationException` at the first `Send` | Build error SNW0001 |
| Two handlers for one request | Last registered wins, silently | Build error SNW0002 |
| Handlers in assemblies loaded at runtime (plugins) | Supported | Not supported; handlers must be compile-time references |

### Behavior order

**Under the compatibility package**, behaviors run in the order they are listed in `UseMediatRCompatibility`, first listed outermost, as in MediatR.

**Natively**, behaviors are ordered by `order:` (lower values run first, outermost). Behaviors applied with `[assembly: ApplyBehavior(...)]` and `[Use(...)]` carry their own `Order`.

**Fixed stages surround your behaviors.** This is the difference most likely to need a code change:

- Admission, access, rate limiting, validation and resource authorization run **before** every behavior. A logging behavior no longer sees requests that fail validation; the telemetry stage records them instead.
- The unit of work, before and after hooks, and the handler run **inside** the behaviors. A MediatR `TransactionBehavior` that opens a transaction around `next()` would now wrap the framework's unit of work. Remove it when you adopt `[Transactional]`; keep it only for routes that are not transactional.
- Pre- and post-processors become hooks that run inside the transaction, after all behaviors. In MediatR they run as part of the behavior chain.

Run `dotnet sinew explain <MessageType>` to print the exact order of every stage, behavior, hook and exception handler for a route.

### Publish strategies

| | MediatR | Sinew |
|---|---|---|
| Default | `ForeachAwaitPublisher`: sequential | Sequential |
| Choose per notification | Not built in | `[PublishStrategy(PublishStrategy.Parallel)]` on the event |
| Choose globally | `NotificationPublisherType` | `o.Events.DefaultPublishStrategy`, or `NotificationPublisherType` under the compatibility package |
| Custom | `INotificationPublisher` | `IEventPublisher` |
| Sequential, a handler throws | Stops; later handlers do not run; exception propagates | Same |
| Parallel, handlers throw | `Task.WhenAll`: the first exception propagates | All handlers run to completion; one failure propagates as is; several propagate as an `AggregateException` |
| Local handler failure inside a transactional command | No transaction concept | The exception propagates and the unit of work rolls back |

Handler isolation (each handler with its own retries, dedupe and quarantine) applies to handlers that receive an event through the outbox: integration events from a transport and `[LocalQueue]` handlers with `Mode = LocalQueueMode.Durable`. In-process `IEvent` handlers run inline, as in MediatR.

### Exceptions

- **Handler exceptions propagate unchanged** from `SendAsync`, as with MediatR's `Send`.
- **New failure kinds.** The pipeline can now reject a call before your handler runs: access denied, shed under overload, invalid input, or a before hook returning `NotFound` or `Forbidden`. `SendAsync` throws for these, with an exception that carries the same `FailureKind` and ProblemDetails-compatible `Problem` as `DispatchResult<T>`. Use `TrySendAsync` where these are expected, so the failure path does not pay for an exception. HTTP bindings already do.
- **Validation.** If you caught FluentValidation's `ValidationException` thrown by a validation behavior, update the `catch` or move to `TrySendAsync` and check `Failure == FailureKind.Invalid`. Sinew's own `IValidator<TMessage>` has the same simple name as FluentValidation's; use a namespace alias if you keep FluentValidation for a while.
- **Exception handlers** are tried from the most specific exception type to the least, as in MediatR. **Exception actions** run for exceptions that no exception handler handled, matching MediatR's default `ApplyForUnhandledExceptions` strategy, and the exception is then rethrown.

### Cancellation and ValueTask

- Every native API returns `ValueTask` or `ValueTask<T>`. Await each one exactly once. To combine several, call `.AsTask()` first: `await Task.WhenAll(a.AsTask(), b.AsTask())`.
- A native behavior passes the message and token on: `next.InvokeAsync(message, ct)`. MediatR's `next()` captured them.
- The token a handler receives is linked to the caller's deadline and to `[Timeout(Seconds = ...)]` if the route declares one. A timeout counts as a transient failure on message routes.
- **Durable messages do not inherit the request's deadline or token.** An HTTP request that times out after `OrderPlaced` was committed does not cancel its delivery. Message types that genuinely expire declare `[Expires(Seconds = ...)]`.

### Lifetimes and scopes

| | MediatR | Sinew |
|---|---|---|
| Handler lifetime | Transient by default (`cfg.Lifetime` sets it for all handlers) | Scoped by default, resolved from the caller's scope. `[HandlerLifetime(HandlerLifetime.Singleton)]` or `Transient` on a handler class changes that one handler; `cfg.Lifetime` is ignored |
| Mediator lifetime | `IMediator` transient | `IDispatcher` scoped, because it carries the caller context |
| Scope per call | None | None; the handler runs in the caller's DI scope |
| Inject into a singleton or `BackgroundService` | Compiles; fails at runtime when a handler needs a scoped `DbContext` | Captive dependency; DI scope validation (on by default in Development) rejects it at startup |

In a background service, create a scope per unit of work and dispatch as the system:

```csharp
public sealed class RepriceJob(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>().AsSystem("nightly-reprice");
        await dispatcher.SendAsync(new RebuildBestSellers(), stoppingToken);
    }
}
```

For recurring work, prefer `o.Recurring<RebuildBestSellers>(...)`, which runs once per due time across the cluster and sets the caller for you.

### Licence key logging

MediatR 13 and later log a warning at startup when no licence key is configured, and keep running. After migration:

- remove `cfg.LicenseKey` and the secret behind it;
- check `dotnet list package --include-transitive` for MediatR pulled in by another library; if one is still there and registers MediatR, the warnings continue and so does the licence obligation;
- search your logs for the MediatR licence warning after deployment to confirm it has stopped.

Sinew has no licence key and logs nothing about licensing.

## Testing during migration

| Before | After |
|---|---|
| Mock `ISender` with Moq or NSubstitute | Keep the mocks under the compatibility package; for native code, use `FakeDispatcher` and assert on `fake.Sent`, `fake.Published`, `fake.Scheduled` |
| Call a handler directly | Unchanged |
| Integration test through `WebApplicationFactory` | Unchanged, or `TestHost` for the pipeline without HTTP |
| No test of behavior order | `TestHost` runs the real pipeline; `dotnet sinew explain` shows the order |

See [testing](/guide/testing).

## Migration checklist

- [ ] Inventory taken: packages (including transitive), behaviors and their order, publisher, custom publishers, exception handlers and actions, licence key.
- [ ] MediatR pinned to 12.5.0 if the migration spans a licence period.
- [ ] `MediatR` and `MediatR.Contracts` replaced by `Sinew.Compat.MediatR` and `Sinew.Abstractions`.
- [ ] `AddMediatR` replaced by `AddSinew(o => o.UseMediatRCompatibility(...))`; scanning calls removed; behaviors listed in the original order.
- [ ] Build clean: SNW0001, SNW0002 and SNW0201 resolved.
- [ ] Transaction behaviors reviewed against the fixed unit-of-work stage.
- [ ] Parallel publish exception handling reviewed.
- [ ] `catch` blocks around `Send` reviewed for validation and new failure kinds.
- [ ] Singletons and background services that injected `IMediator` now create a scope.
- [ ] At least one `TestHost` test per service.
- [ ] Licence key and secret removed; no MediatR left in the transitive graph; no licence warnings in logs.
- [ ] Plan agreed for moving routes to native interfaces and removing the compatibility package.

## Related

- [Concepts](/introduction/concepts)
- [Handlers](/guide/handlers/)
- [Middleware](/guide/handlers/middleware)
- [Local events and publish strategies](/guide/handlers/events)
- [Testing](/guide/testing)
- [Choosing Sinew](/introduction/choosing)
