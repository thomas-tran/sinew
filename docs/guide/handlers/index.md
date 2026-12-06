# Handlers

A handler is the class that does the work for a message. You implement one interface per message, take your dependencies through the constructor, and the source generator does the rest: it finds the handler, registers it in DI and writes the code that calls it. There is no assembly scanning at runtime.

This page covers the handler interfaces, discovery, DI lifetimes and scopes, cancellation, polymorphic handlers, what the generated code looks like, and the build-time diagnostics. Every C# block comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Features that are designed but not built are in [Planned, not yet available](#planned-not-yet-available), fenced as `text`.

::: info Status
Stage 1 is built: command, query, event and stream handlers, hooks, behaviors and `Sinew.Testing`. `IMessageContext`, pure handlers, batch handlers, open-generic handlers and the analyzer `SNW0201` are not. See [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md).
:::

## Quick start

<<< @/../samples/DocSamples/Handlers.cs#quick-start{csharp}

Register Sinew and the generated module of the project, then dispatch from anywhere that has an `IDispatcher`:

<<< @/../samples/DocSamples/Handlers.cs#quick-start-registration{csharp}

<<< @/../samples/DocSamples/Handlers.cs#quick-start-caller{csharp}

`IDispatcher` is scoped. It is created inside a DI scope that has a caller; a dispatch in a scope with no caller is denied with `no-caller-context`. An entry adapter sets the caller once per scope. The only adapter today is the test host, and a program can set `CallerContext.System(reason)` itself.

## Handler interfaces

| Interface | Message | Returns | Handlers per message |
|---|---|---|---|
| `ICommandHandler<TCommand>` | `ICommand` | `ValueTask` | Exactly one |
| `ICommandHandler<TCommand, TResult>` | `ICommand<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IQueryHandler<TQuery, TResult>` | `IQuery<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IEventHandler<TEvent>` | `IEvent` | `ValueTask` | Zero or more |
| `IStreamQueryHandler<TQuery, TItem>` | `IStreamQuery<TItem>` | `IAsyncEnumerable<TItem>` | Exactly one |

`IIntegrationEvent`, `IBatchHandler<TEvent>` and sagas are designed but not built. A handler class's `HandleAsync` takes the message and a `CancellationToken` last.

### Command handlers

<<< @/../samples/DocSamples/Handlers.cs#add-to-cart{csharp}

A command that returns a result uses `ICommandHandler<TCommand, TResult>`. `ICallerContext` is injectable, and a handler can dispatch further messages through `IDispatcher`:

<<< @/../samples/DocSamples/Handlers.cs#place-order{csharp}

An expected failure (unknown SKU, unknown cart) is reported by throwing `DispatchFailedException` with a `DispatchProblem`. `TrySendAsync` returns it as a value; `SendAsync` lets it propagate. Any other exception is unexpected and is never swallowed. See [error handling](/guide/handlers/error-handling).

There is no unit of work yet: nothing commits or rolls back after the handler returns, so a handler that writes to a database calls its own `SaveChangesAsync`. `[Transactional]`, `[Idempotent]` and the outbox are designed for stage 2.

### Event handlers

<<< @/../samples/DocSamples/Handlers.cs#reserve-stock{csharp}

An event handler is an ordinary handler of a local event: it runs inside `PublishAsync`, in the publisher's scope. How events fan out and what happens when a handler fails is covered in [events](/guide/handlers/events).

### Handler rules

- **A handler class may implement several handler interfaces**, for example a projection that handles `OrderPlaced`, `OrderConfirmed` and `OrderShipped`. Each interface is a separate route.
- **Handlers must be non-abstract, non-generic and public or internal.** A private, protected or generic handler is ignored and reported as SNW0003.
- **Do not catch and swallow exceptions to hide failures.** Let them propagate.
- **Do not call another service's database.** Publish an event or send a command.

## Discovery

The source generator runs during build. For every project that references `Sinew`, it:

1. Finds every class that implements a handler, hook, behavior, validator or resource authorizer interface.
2. Matches each handler to its message and checks the rules: exactly one handler per command, query or stream query, and its result type matches the message's.
3. Emits one route per message and one module: a DI registration method named `Add{Name}Module()`.

`{Name}` is the last segment of the assembly name. When the NuGet package is used, `<SinewModuleName>` in the project file overrides it; that property reaches the generator through the package's build props. Two projects named `A.Core` and `B.Core` collide unless one sets it. There is no `[assembly: SinewModule]` to write: the generator emits that attribute itself.

Tests start a module directly: `TestHost.StartAsync(s => s.AddDocSamplesModule())`.

There is no runtime discovery. A handler in an assembly that is not referenced at build time does not exist for the dispatcher. That is what makes Native AOT and trimming work, and it means a handler cannot be added by dropping a DLL into a folder.

## DI lifetimes and scopes

| Item | Registered as |
|---|---|
| Handlers, behaviors, validators, hooks, resource authorizers | Scoped, always (even with no constructor parameters) |
| `IDispatcher`, `ICallerContext`, `ICallerContextAccessor` | Scoped |
| `TimeProvider` | Singleton, `TimeProvider.System` unless you registered another |

The generated module registers each type with `TryAddScoped`, so a registration you made earlier wins.

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-lifetimes{csharp}

**The handler runs in the caller's DI scope.** Sinew does not create a scope per dispatch. In an ASP.NET Core request the handler would share the request's scope, so it receives the same `DbContext` as the endpoint and any other handler dispatched in that request. Nested dispatch (`SendAsync` from inside a handler) shares the scope too. The parallel event strategy is the one exception: each handler gets a child scope with the caller copied. See [events](/guide/handlers/events).

Where your code is the entry, you create the scope and set the caller. A background job does it like this:

<<< @/../samples/DocSamples/Handlers.cs#nightly-job{csharp}

::: warning
Because handlers share the caller's scope, a scoped `DbContext` is shared too. Do not run two dispatches concurrently in one scope (for example `Task.WhenAll` over several `SendAsync` calls). EF Core contexts are not thread-safe. Concurrent dispatches in one scope also share one nesting counter, so many at once count together towards `MaxNestingDepth` (default 16).
:::

## Cancellation

Every handler receives the `CancellationToken` that the caller passed to `SendAsync`, `TrySendAsync` or `PublishAsync`. Pass it to every async call. A token that is already cancelled when the dispatch starts throws `OperationCanceledException` before any handler runs, and `TrySendAsync` never maps cancellation to a failure. A caller whose `ICallerContext.Deadline` has passed is rejected with `FailureKind.Shed`.

A handler that ignores its token keeps running; the framework cannot abort it.

The entries that cancel the token for you (HTTP disconnect, consumer shutdown, `[Timeout]`) belong to packages that are not built yet.

## Polymorphic handlers

A handler for an interface or base type handles every concrete event that implements it. The generator expands it at build time over the event types it knows about, so there is no runtime type check.

<<< @/../samples/DocSamples/Handlers.cs#polymorphic{csharp}

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-polymorphic{csharp}

This applies to events only. A handler for an interface or abstract base of a command, query or stream query would never be called, because a message is routed by its runtime type; the generator reports it as SNW0004. Validators, resource authorizers and hooks, on the other hand, may target an interface; see [validation](/guide/handlers/validation).

## What the generator emits

You never edit generated code, but you can read it. Set `<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>` and look under `obj/`. This is the route for `PlaceOrder` from the [middleware sample](/guide/handlers/middleware), shortened (type names without `global::`, constructor and descriptor elided). The internal names and shapes are not a public API.

```text
internal sealed class DocSamples_Middleware_PlaceOrder_Route : Route<PlaceOrder, OrderReceipt>
{
    public override ValueTask<OrderReceipt> InvokeStage(int stage, PlaceOrder message, DispatchScope scope, CancellationToken ct) => stage switch
    {
        0 => scope.GetRequiredService<Timing<PlaceOrder, OrderReceipt>>().HandleAsync(message, new Next<PlaceOrder, OrderReceipt>(this, scope, 1), ct),
        1 => scope.GetRequiredService<TenantAudit<PlaceOrder, OrderReceipt>>().HandleAsync(message, new Next<...>(this, scope, 2), ct),
        2 => scope.GetRequiredService<FraudCheck<PlaceOrder, OrderReceipt>>().HandleAsync(message, new Next<...>(this, scope, 3), ct),
        _ => InvokeHandlerAsync(message, scope, ct),
    };

    private static async ValueTask<OrderReceipt> InvokeHandlerAsync(PlaceOrder message, DispatchScope scope, CancellationToken ct)
    {
        var result = await scope.GetRequiredService<PlaceOrderHandler>().HandleAsync(message, ct);
        await scope.GetRequiredService<WriteAuditRecord>().AfterAsync(message, result, ct);
        return result;
    }
}
```

Points to notice:

- Each route is straight-line code. Only behaviors whose constraints match `PlaceOrder` appear, and hooks are called by name, with no lookup.
- The continuation `Next` is a struct over objects that already exist, so a call that completes synchronously allocates nothing.
- Admission, access, validation and resource authorization run in the base class before `InvokeStage(0, ...)`.

See [source generator design](/design/source-generator) for details.

## Diagnostics

The generator reports these at build time. Only these exist today.

| ID | Severity | Rule |
|---|---|---|
| SNW0001 | Error | A command, query or stream query has no handler, or its handler's result type differs |
| SNW0002 | Error | A command, query or stream query has more than one handler |
| SNW0003 | Error | A type that implements a Sinew contract is private, protected or generic, so generated code cannot use it |
| SNW0004 | Error | A handler is for an abstract or interface message type that is never dispatched |
| SNW0011 | Error | A type named by `[Use]` or `[assembly: ApplyBehavior]` is not an open generic behavior with two type parameters |
| SNW0012 | Error | The behavior named by `[Use]` has constraints the message does not satisfy |

SNW0001 does not apply to events: zero handlers is valid. The analyzers (`SNW0101`, `SNW0102`, `SNW0201` and the code fixes) are designed and not built; the [analyzer reference](/reference/analyzers) lists them with their planned behaviour.

## Failure behaviour

- An expected failure (`DispatchFailedException`, from a hook, a validator, access or your handler) propagates from `SendAsync`. `TrySendAsync` returns a `DispatchResult<T>` with the failure kind: `Shed`, `Denied`, `Invalid`, `NotFound`, `Conflict` or `Error`.
- Any other exception propagates unchanged from `SendAsync`. `TrySendAsync` maps it to `FailureKind.Error` with code `unhandled-exception` and logs it; the exception message is not copied into the problem.
- A message with no route fails with `route-not-found`.

## Testing

Start the real pipeline with the test host:

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-query{csharp}

For a handler with no pipeline involvement, construct it directly and pass a `FakeDispatcher`:

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-fake-dispatcher{csharp}

See [testing](/guide/testing).

## Planned, not yet available

::: warning Planned, not yet available
Nothing in this section exists in the code. It is the intended design, fenced as `text` so it is not mistaken for working code.
:::

**`IMessageContext`** would expose `MessageId`, `CorrelationId`, `CausationId`, `Tenant`, `Attempt`, `IdempotencyKey`, `Headers`, `ReceivedAt` and `Transport` to a handler. Its main use is passing a stable `IdempotencyKey` to a downstream call so a retried handler does not charge a card twice:

```text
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

**Pure handlers** would return the messages to send with the result instead of injecting `IDispatcher`, so unit tests need no fakes. A command handler implements `IPureCommandHandler<TCommand, TResult>` and returns `Handled.With(result).Publish(evt).Send(cmd)`; with no result it returns `Handled.Empty.Publish(...)`. The messages would be staged as `PublishAsync` and `SendAsync` stage them.

**Open-generic handlers** (`GetByIdHandler<TEntity>` closed over every `GetById<T>` the compilation uses) are not supported. A generic handler class is ignored and reported as SNW0003. Write one handler per message.

**Integration events, batch handlers and sagas**: see [events](/guide/handlers/events), [batching](/guide/handlers/batching) and [sagas](/guide/sagas).

**Analyzer SNW0201** would warn on blocking calls (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) inside a handler and offer a code fix to `await`. SNW0204 would warn when a handler on a durable route calls `HttpClient` without the idempotency key.

## Related

- [Messages](/guide/messages)
- [Events](/guide/handlers/events)
- [Middleware](/guide/handlers/middleware)
- [Error handling](/guide/handlers/error-handling)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline)
- [Migrating from MediatR](/introduction/from-mediatr)
