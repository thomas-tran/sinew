---
title: Handlers
description: "The handler interfaces, how the source generator discovers and registers them, lifetimes, cancellation, polymorphic and generic handlers, and the build-time diagnostics."
type: concept
area: dispatch
verified: 5457b84
---

# Handlers

A handler is the class that does the work for a message. You implement one interface per message, take your dependencies through the constructor, and the source generator does the rest: it finds the handler, registers it in DI and writes the code that calls it. There is no assembly scanning at runtime.

This page covers the handler interfaces, discovery, DI lifetimes and scopes, cancellation, polymorphic handlers, generic handlers, what the generated code looks like, and the build-time diagnostics. Every C# block comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Features that are not built are listed under [Limits and non-goals](#limits-and-non-goals).

::: info Status
Built. Tested on .NET 10 and .NET 11: command, query, event and stream handlers, handler lifetimes, generic handlers, hooks, behaviors, the analyzer SNW0201 and `Sinew.Testing`. Verified against the in-process dispatcher and the test host. Not built: `IMessageContext`, pure handlers, a unit of work (`[Transactional]`) for local handlers. See [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md).
:::

## Quick start

<<< @/../samples/DocSamples/Handlers.cs#quick-start{csharp}

Register Sinew and the generated module of the project, then dispatch from anywhere that has an `IDispatcher`:

<<< @/../samples/DocSamples/Handlers.cs#quick-start-registration{csharp}

<<< @/../samples/DocSamples/Handlers.cs#quick-start-caller{csharp}

`IDispatcher` is scoped. It is created inside a DI scope that has a caller; a dispatch in a scope with no caller is denied with `no-caller-context`. An entry adapter sets the caller once per scope. The adapters are the test host, the HTTP bindings of `Sinew.AspNetCore`, its `UseSinewCaller()` for controllers and hand-written endpoints (see [HTTP endpoints](/guide/http)), and the consumer host, which runs a received message as a workload caller; a background job or a program creates its scope with `CreateSystemScope(reason)`.

## Handler interfaces

| Interface | Message | Returns | Handlers per message |
|---|---|---|---|
| `ICommandHandler<TCommand>` | `ICommand` | `ValueTask` | Exactly one |
| `ICommandHandler<TCommand, TResult>` | `ICommand<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IQueryHandler<TQuery, TResult>` | `IQuery<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IEventHandler<TEvent>` | `IEvent` | `ValueTask` | Zero or more |
| `IStreamQueryHandler<TQuery, TItem>` | `IStreamQuery<TItem>` | `IAsyncEnumerable<TItem>` | Exactly one |

Three messaging features use other handler shapes and are covered in their own guides. An `IIntegrationEvent` is an `IEvent`, so `IEventHandler<T>` handles it when the consumer host delivers it ([publishing integration events](/guide/messaging/publishing-integration-events)). `IBatchHandler<T>` is discovered like the others and subscribed with `SubscribeBatch<T>`; a contract has one ([batching](/guide/handlers/batching)). A saga is a `Saga<TState>` class ([lightweight sagas](/guide/messaging/lightweight-sagas)). A handler class's `HandleAsync` takes the message and a `CancellationToken` last.

### Command handlers

<<< @/../samples/DocSamples/Handlers.cs#add-to-cart{csharp}

A command that returns a result uses `ICommandHandler<TCommand, TResult>`. `ICallerContext` is injectable, and a handler can dispatch further messages through `IDispatcher`:

<<< @/../samples/DocSamples/Handlers.cs#place-order{csharp}

An expected failure (unknown SKU, unknown cart) is reported by throwing `DispatchFailedException` with a `DispatchProblem`. `TrySendAsync` returns it as a value; `SendAsync` lets it propagate. Any other exception is unexpected and is never swallowed. See [error handling](/guide/handlers/error-handling).

There is no unit of work yet: nothing commits or rolls back after the handler returns, so a handler that writes to a database calls its own `SaveChangesAsync`. There is no `[Transactional]` attribute. For messages that travel through a transport, the outbox and inbox in `Sinew.Messaging` provide transactions: see [outbox and relay](/guide/messaging/outbox-and-relay).

### Event handlers

<<< @/../samples/DocSamples/Handlers.cs#reserve-stock{csharp}

An event handler is an ordinary handler of a local event: it runs inside `PublishAsync`, in the publisher's scope. How events fan out and what happens when a handler fails is covered in [events](/guide/handlers/events).

### Handler rules

- **A handler class may implement several handler interfaces**, for example a projection that handles `OrderPlaced`, `OrderConfirmed` and `OrderShipped`. Each interface is a separate route.
- **Handlers must be non-abstract and public or internal.** A private or protected handler is ignored and reported as SNW0003. A handler may be generic; see [generic handlers](#generic-handlers).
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
| Handlers | Scoped, unless the class has `[HandlerLifetime]` ([below](#choosing-a-handler-lifetime)) |
| Behaviors, validators, hooks, resource authorizers | Scoped, always (even with no constructor parameters) |
| `IDispatcher`, `ICallerContext`, `ICallerContextAccessor` | Scoped |
| `TimeProvider` | Singleton, `TimeProvider.System` unless you registered another |

The generated module registers each type with `TryAddScoped`, `TryAddSingleton` or `TryAddTransient`, so a registration you made earlier wins.

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-lifetimes{csharp}

### Choosing a handler lifetime

Put `[HandlerLifetime]` on a handler class to register it as a singleton or transient. Without the attribute nothing changes: the handler is scoped, which is what a handler that uses the request's `DbContext` needs.

| Lifetime | Instances | Choose it when | Watch for |
|---|---|---|---|
| `Scoped` (default) | One per DI scope, created on first use | The handler uses scoped services such as a `DbContext` or `ICallerContext` | Nothing special |
| `Singleton` | One for the life of the container, shared by every dispatch and every thread | The handler holds no per-request state and depends only on singletons | It must be thread-safe, it cannot take a scoped service (SNW0005, below), and it is disposed only when the container is |
| `Transient` | A new instance every time a route resolves the handler | The handler keeps state in fields while it runs | A disposable transient is kept by the scope until the scope ends (SNW0009, below) |

<<< @/../samples/DocSamples/Lifetimes.cs#singleton-handler{csharp}

<<< @/../samples/DocSamples/Lifetimes.cs#transient-handler{csharp}

<<< @/../samples/DocSamples/Lifetimes.cs#scoped-handler{csharp}

<<< @/../tests/DocSamples.Tests/LifetimesTests.cs#test-handler-lifetimes{csharp}

The attribute applies to the class, which is registered once: a class that implements several handler interfaces has one lifetime for all of them. It is not inherited. Validators, authorizers, hooks and behaviors are always scoped; `[HandlerLifetime]` on a class that implements no handler interface is ignored and reported as SNW0006. A value that is not a member of `HandlerLifetime` registers the handler as scoped.

The lifetime does not change how a route finds the handler: generated code resolves it from the dispatch scope in every case. A singleton or scoped handler on a warm scope allocates nothing (the allocation gate runs a singleton route); a transient handler allocates its instance on every dispatch. A transient class that is both a handler and a hook gets a separate instance for each use. A singleton handler is shared by every thread, so two dispatches can run it at the same time.

**What the build checks.** The generator sees declarations, not your host's registrations, so it checks two things:

- **SNW0005 (error).** A singleton whose largest public constructor takes `IDispatcher`, `ICallerContext`, `ICallerContextAccessor` (or the MediatR compatibility `IMediator`, `ISender`, `IPublisher`), or a type the same module registers as scoped such as a validator or another scoped handler. The first dispatch would fail scope validation, and without validation the singleton would keep the first scope's instance for ever.
- **SNW0009 (warning).** A transient handler that implements `IDisposable` or `IAsyncDisposable`. The container keeps every instance until its scope ends, so a long-lived scope, such as a hosted service that never disposes its scope, collects one per dispatch.

```text
error SNW0005: 'GetRateHandler' is registered as a singleton but its constructor takes 'IDispatcher', which is scoped.
```

**What the build cannot check.** A singleton that takes a `DbContext`, a `HttpClient` factory result or any other service your host registers as scoped. The generator does not see those registrations. The container does, when scope validation is on: it is on by default in the ASP.NET Core Development environment, and `validateScopes: true` turns it on anywhere. A singleton with such a dependency then fails at its first dispatch with `Cannot consume scoped service ... from singleton`; with validation off it silently keeps the instance of the first scope. Run your tests with validation on. A test in the repository pins this failure.

SNW0006 and SNW0009 are warnings reported by the generator against a file position, so a `#pragma warning disable` does not silence them. Set `dotnet_diagnostic.SNW0009.severity` in `.editorconfig` or list the ID in `NoWarn`.

There is no assembly-wide default lifetime. A project-wide singleton default would make every handler that later takes a scoped service fail at run time, and the attribute keeps the choice visible at the class. A default can be added later without changing what exists.

**The handler runs in the caller's DI scope.** Sinew does not create a scope per dispatch. In an ASP.NET Core request the handler would share the request's scope, so it receives the same `DbContext` as the endpoint and any other handler dispatched in that request. Nested dispatch (`SendAsync` from inside a handler) shares the scope too. The parallel event strategy is the one exception: each handler gets a child scope with the caller copied. See [events](/guide/handlers/events).

Where your code is the entry, you create the scope and name the reason. `CreateSystemScope` gives it the system caller and writes the reason to the audit log ([background jobs](/guide/security/access#background-jobs)):

<<< @/../samples/DocSamples/Handlers.cs#nightly-job{csharp}

::: warning
Because handlers share the caller's scope, a scoped `DbContext` is shared too. Do not run two dispatches concurrently in one scope (for example `Task.WhenAll` over several `SendAsync` calls). EF Core contexts are not thread-safe. Concurrent dispatches in one scope also share one nesting counter, so many at once count together towards `MaxNestingDepth` (default 16).
:::

## Cancellation

Every handler receives the `CancellationToken` that the caller passed to `SendAsync`, `TrySendAsync` or `PublishAsync`. Pass it to every async call. A token that is already cancelled when the dispatch starts throws `OperationCanceledException` before any handler runs, and `TrySendAsync` never maps cancellation to a failure. A caller whose `ICallerContext.Deadline` has passed is rejected with `FailureKind.Shed`.

A handler that ignores its token keeps running; the framework cannot abort it.

An HTTP disconnect cancels the token of a handler reached through `MapCommand` or `MapQuery`, and the consumer host cancels it on shutdown. There is no `[Timeout]` attribute.

## Polymorphic handlers

A handler for an interface or base type handles every concrete event that implements it. The generator expands it at build time over the event types it knows about, so there is no runtime type check.

<<< @/../samples/DocSamples/Handlers.cs#polymorphic{csharp}

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-polymorphic{csharp}

This applies to events only. A handler for an interface or abstract base of a command, query or stream query would never be called, because a message is routed by its runtime type; the generator reports it as SNW0004. Validators, resource authorizers and hooks, on the other hand, may target an interface; see [validation](/guide/handlers/validation).

## Generic handlers

A generic handler class handles a family of generic messages, the way a MediatR code base writes one `CreateHandler<T>` for every `Create<T>`. The generator closes it at build time, so there is no `MakeGenericType` and no run-time type construction, and the result stays Native AOT compatible. The `samples/GenericHandlers` program, published with Native AOT in CI, uses a generic command family and a singleton generic handler.

<<< @/../samples/DocSamples/GenericHandlers.cs#generic-command{csharp}

When the handler's result is the type parameter, the handler is closed from the message alone:

<<< @/../samples/DocSamples/GenericHandlers.cs#generic-query{csharp}

Events work the same way. A handler may also be written for a bare type parameter; that form is for events only, and it must be constrained, because it attaches to every event that satisfies the constraint:

<<< @/../samples/DocSamples/GenericHandlers.cs#generic-event{csharp}

<<< @/../samples/DocSamples/GenericHandlers.cs#generic-bare-event{csharp}

### How a generic handler gets its routes

1. The generator reads each generic handler class as a pattern over its own type parameters: the message and result its contracts name, and the constraints of each parameter.
2. It collects the **closed generic message types written in the source of the project**: every place a name such as `Register<Lamp>` appears, whether in a method signature, a field, a local, a `new` expression, a `typeof`, or a generic argument.
3. For each closed message it matches the handler's message and result against the closed type, fills in the type parameters, and checks the constraints (`class`, `struct`, `new()`, base types and interfaces, other type parameters).
4. When everything fits, it writes an ordinary route and registration for the closed handler type, as if you had written `RegisterHandler<Lamp>` by hand. The route ID is the closed name, for example `DocSamples.GenericHandlers.Register<DocSamples.GenericHandlers.Lamp>`.

<<< @/../samples/DocSamples/GenericHandlers.cs#closed-types{csharp}

<<< @/../tests/DocSamples.Tests/GenericHandlersTests.cs#test-generic-handlers{csharp}

Everything declared on the message applies to each closed route: `[Access]`, `[Use]`, assembly-wide behaviors, and validators, authorizers and hooks written for a closed type, a base type or an interface of the message. The `[HandlerLifetime]` of the generic class applies to each closed registration, and each closed type is its own registration, so a singleton `TallyHandler<Product>` and `TallyHandler<Customer>` are two instances.

### What is supported

| Case | Result |
|---|---|
| Command, query and stream handler for `Create<T>`, `GetById<T>` and similar | Closed over every closed type written in the project |
| Type parameters nested in the message (`Store<Wrapper<T>>`) or used in the result (`IQuery<T>`) | Matched by structure |
| Several type parameters (`Convert<TFrom, TTo>`) | Every parameter must be determined by the message and result together |
| Event handler for `Registered<T>` | Closed over every closed event written in the project |
| Event handler for a bare `T` with a constraint (`where T : IAuditedEvent`) | Closed over each concrete event of the project, and of referenced assemblies that use Sinew, that satisfies the constraint |
| Generic message defined in another assembly | The message type may come from anywhere; the handler and the closed name must be in this project |
| `[HandlerLifetime]` on the generic class | Applies to each closed registration |

### What is rejected or not found

| Case | Result |
|---|---|
| Command, query or stream handler for a bare type parameter (`ICommandHandler<T, Guid>`) | SNW0007: it would handle every message |
| A type parameter the message and result do not determine | SNW0007 names the parameter |
| `unmanaged` constraint | SNW0007: not supported on a generic handler |
| A closed type with a private or protected type argument | SNW0007: generated code cannot name it |
| A type parameter inside an array, tuple or type nested in a generic type | SNW0007 |
| A generic validator, resource authorizer, hook, or a generic class nested in a generic type | SNW0003: only handlers may be generic |
| A generic handler that no closed message in the project can use | SNW0008 (warning): it is never registered |
| A closed message of this project that no handler covers, including one whose type arguments fail the handler's constraints | SNW0001, as for any message |
| Two handlers for one closed message, for example a generic one and a hand-written `ICommandHandler<Create<Product>, Guid>` | SNW0002. The hand-written handler does not take precedence |
| A closed type that is never written out in the source, for example one produced only by type inference (`Create.Of(product)` with no `Create<Product>` anywhere) | Not found. No diagnostic, no route: the dispatch fails with `route-not-found`. Write the type once, as a return type or a typed local |
| A closed type written only in another project | Not found by this project. Each project closes its own handlers |
| A generic handler for a base type or interface of a generic event | Not supported: the handler's message must match the closed event type exactly |
| A type closed at run time with reflection | No route, by design |

The nullable annotation of a type argument is ignored: `Echo<string>` and `Echo<string?>` are one type and get one route.

**Cost.** The generator considers every generic name in the source of the project and rejects almost all of them by symbol kind before doing any work. No build-time measurement has been taken yet. The discovery step is cached per file; an edit to one file re-reads only that file. The generator does not scan method bodies for inferred types, which is why an inferred closed type is not found.

## What the generator emits

You never edit generated code, but you can read it. Set `<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>` and look under `obj/`. A route's file is named after its message; when the name is over 120 characters, as a closed generic message can make it, the end is replaced by a hash. This is the route for `PlaceOrder` from the [middleware sample](/guide/handlers/middleware), shortened (type names without `global::`, constructor and descriptor elided). The internal names and shapes are not a public API.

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

The generator reports these at build time. These are the IDs the code reports.

| ID | Severity | Rule |
|---|---|---|
| SNW0001 | Error | A command, query or stream query has no handler, or its handler's result type differs |
| SNW0002 | Error | A command, query or stream query has more than one handler |
| SNW0003 | Error | A type that implements a Sinew contract is private or protected, nested in a generic type, or a generic validator, authorizer or hook, so generated code cannot use it |
| SNW0004 | Error | A handler is for an abstract or interface message type that is never dispatched |
| SNW0005 | Error | A singleton handler takes a service that is scoped: a Sinew service, or a type this module registers as scoped |
| SNW0006 | Warning | `[HandlerLifetime]` is on a class that implements no handler interface, so it is ignored |
| SNW0007 | Error | A generic handler cannot be closed: a bare type parameter as the message of a command or query, a type parameter the message does not determine, an `unmanaged` constraint, or a closed type that generated code cannot name |
| SNW0008 | Warning | A generic handler is never registered because no closed message it can handle is written in the project |
| SNW0009 | Warning | A transient handler is disposable, so the scope keeps every instance until it ends |
| SNW0011 | Error | A type named by `[Use]` or `[assembly: ApplyBehavior]` is not an open generic behavior with two type parameters |
| SNW0012 | Error | The behavior named by `[Use]` has constraints the message does not satisfy |
| SNW0016 | Warning | A validator, resource authorizer or hook is for a message whose handler is in another project, so it is not registered and never runs |
| SNW0017 | Warning | An `[assembly: ApplyBehavior]` names a namespace where it matches only events, which have no behaviors, so it never runs |
| SNW0018 | Error | Two or more batch handlers for one contract, and the project registers none of them itself |
| SNW0201 | Warning | A handler, behavior or hook blocks on a task (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`); reported by `Sinew.Analyzers`, with a code fix that awaits |

SNW0016 means a validator, resource authorizer or hook sits in a project that has no handler for its message. A project registers these only on the routes it generates, and a route is generated where the handler is, so the type is ignored and, for an authorizer, the route is not protected. Move the type into the project that holds the handler. A warning does not fail the build unless warnings are errors; to make this one fail it, set `dotnet_diagnostic.SNW0016.severity = error` in `.editorconfig`.

SNW0001 does not apply to events: zero handlers is valid. It also applies to a closed generic message written in the project that no handler covers. `SNW0101` and `SNW0102` are not built. The [analyzer reference](/reference/analyzers) lists the rules that exist.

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

## Limits and non-goals

- `IMessageContext` (message ID, attempt and idempotency key inside a handler) is not built. A handler that needs the key reads it from the `ConsumeContext` of a messaging handler instead: see [consumer and inbox](/guide/messaging/consumer-and-inbox).
- Pure handlers (a handler that returns the messages to send) are not built.
- A handler is single-message. Batch handlers exist only for transport messages: see [batching](/guide/handlers/batching).
- Handlers are found at build time only. A handler in an unreferenced assembly does not exist for the dispatcher.
- Concurrent dispatches in one scope share one nesting counter (`MaxNestingDepth`, default 16).

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `route-not-found` at run time | The module is not registered, or a generic closed type is never written in the source | Call the project's `Add{Name}Module()`; write the closed type once |
| `error SNW0001` | A command or query has no handler | Add the handler, or use the code fix to generate a stub |
| `Cannot consume scoped service ... from singleton` | A `[HandlerLifetime(Singleton)]` handler takes a scoped service | Make the handler scoped, or inject `IServiceScopeFactory` |

## Security considerations

Every route is checked for access before the handler runs, and a missing caller is denied with `no-caller-context`. Handlers share the caller's DI scope, so a scoped service sees the caller's identity. See [access policy](/guide/security/access).

## Compare and choose

Use a handler for work done in your service. Use a [saga](/guide/sagas) to coordinate several messages over time. Use a [local event](/guide/handlers/events) when other parts of the same service react to a fact.

## Related

- [Messages](/guide/messages)
- [Events](/guide/handlers/events)
- [Middleware](/guide/handlers/middleware)
- [Error handling](/guide/handlers/error-handling)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline)
- [Migrating from MediatR](/introduction/from-mediatr)
