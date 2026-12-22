---
title: Migrating from MediatR
description: Move a MediatR codebase to Sinew in two steps, a package swap with Sinew.Compat.MediatR and then native interfaces, with the exact list of what compiles and what does not.
type: guide
area: introduction
verified: af13b92
---

# Migrating from MediatR

::: info Status
Built. Tested on .NET 10 and .NET 11: `Sinew.Compat.MediatR` (requests, notifications, behaviors, the two built-in notification publishers), with tests in `tests/Sinew.Compat.MediatR.Tests` and a complete program in `samples/Migration.FromMediatR`. Verified against: MediatR 12.5.0 source compatibility of that sample's `Shop.cs`, which was built both ways with the same output. Not built: `Send(object)`, streaming, pre- and post-processors, exception handlers and actions, custom notification publishers, and Native AOT for the compatibility package. Statements about MediatR itself come from its public documentation and were not re-checked for this page.
:::

Sinew keeps MediatR's programming model: requests, handlers, notifications and pipeline behaviors. You migrate in two moves. First swap the package so existing code compiles on Sinew's generated dispatcher. Then move routes to native Sinew interfaces as you touch them, and remove the compatibility package. This guide covers the first move completely and the second in outline.

## Prerequisites

- A solution that builds on MediatR 12.x. The sample was checked against 12.5.0; other versions are not verified.
- Handlers that Sinew can find at build time. A source generator (delivered with the packages below) discovers them in each project.
- A way to give every scope a caller. Sinew denies a dispatch in a scope that has no caller (it fails closed). In a web host, `app.UseSinewCaller()` sets it for controllers and hand-written endpoints from the authenticated user, and the endpoints of `MapCommand` and `MapQuery` set their own; a console program or background service sets one explicitly.
- A read of [What does not compile](#what-does-not-compile). If your code uses anything on that list, plan to rewrite it.

## Step 1: take an inventory

Search the solution for MediatR members that the compatibility package does not provide, and for every `AddMediatR` call.

```bash
grep -rnE "IStreamRequest|IRequestPreProcessor|IRequestPostProcessor|IRequestExceptionHandler|INotificationPublisher|AddMediatR|LicenseKey|Send\(\(object\)" --include=*.cs .
```

Each hit is either a call to delete or code to rewrite as a behavior or a native hook.

## Step 2: swap the package

In each project that references MediatR:

```xml
<!-- Before -->
<PackageReference Include="MediatR" Version="12.5.0" />
<!-- After -->
<PackageReference Include="Sinew.Compat.MediatR" Version="1.0.0" />
```

`Sinew.Compat.MediatR` does not reference MediatR, so it cannot sit next to the real package in one project. It brings the generator and the pipeline attribute. In a netstandard2.0 contracts project, use `Sinew.Abstractions` in place of `MediatR.Contracts`.

## Step 3: replace the registration

Move the registration into `AddSinew`, keep the behaviors in the same order, drop the assembly scan, and call the generated module method of each project that has handlers.

<<< @/../samples/Migration.FromMediatR/Program.cs#registration{csharp}

The generated method is `Add{Project}Module()`, named from the assembly (`AddFromMediatRModule` here). Set `<SinewModuleName>` in a project when two assemblies would end in the same name.

Then give the scope a caller before the first dispatch:

<<< @/../samples/Migration.FromMediatR/Program.cs#scope-and-caller{csharp}

`IMediator` is scoped now. Injecting it into a singleton fails scope validation.

## Step 4: build and run

Request, handler, notification and behavior code stays as it is. The sample's `Shop.cs` is MediatR 12.5.0 code that compiles against both packages:

<<< @/../samples/Migration.FromMediatR/Shop.cs#request-handler{csharp}

<<< @/../samples/Migration.FromMediatR/Shop.cs#notification{csharp}

<<< @/../samples/Migration.FromMediatR/Shop.cs#behavior{csharp}

Run it with `dotnet run -c Release --project samples/Migration.FromMediatR`. Expected result, abridged (the order ID differs on every run):

```text
Command that publishes a notification:
  [log] Handling PlaceOrder
  Reserved 2 x SKU-1 for order <id>.
  Confirmation email queued for order <id>.
  [log] Handled PlaceOrder
  Order <id> total 498.00
...
Rejected by the validation behavior:
  [log] Handling PlaceOrder
  ArgumentException: Quantity must be at least 1. (Parameter 'request')
```

The sample differs from the real-MediatR version by eight lines of `Program.cs` and one line of the project file; `samples/Migration.FromMediatR/README.md` lists them.

## Step 5: run your tests

Run the existing tests, then compare against [Differences you will notice](#differences-you-will-notice). The ones most likely to change a result are handler lifetime, notification order and where a logging behavior sits relative to access and validation.

## Step 6: move routes to native interfaces

Do this one route at a time. A native route uses `ICommand<T>` or `IQuery<T>` with `ICommandHandler<,>` or `IQueryHandler<,>`, returns `ValueTask`, takes a `CancellationToken` named `ct`, and declares who may call it with `[Access]`. [Getting started](/introduction/getting-started) builds the same shop natively:

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp}

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

Native routes can use Sinew validators, hooks and `[Use]` behaviors. MediatR-shaped behaviors run only for MediatR-shaped requests and sit outside every native behavior.

## Step 7: remove the compatibility package

When no file imports the `MediatR` namespace, remove `Sinew.Compat.MediatR` and the `UseMediatRCompatibility` call. The package is a migration aid, not a permanent layer.

## What maps to what

| MediatR | Sinew |
|---|---|
| `IRequest<T>` | `ICommand<T>`. Every MediatR request is a command, never a query. |
| `IRequest` | `IRequest<Unit>`, where `Unit` is `MediatR.Unit`, not `Sinew.Unit` |
| `IRequestHandler<TRequest, TResponse>`, `IRequestHandler<TRequest>` | `ICommandHandler<,>`; `Handle` is forwarded to `HandleAsync` |
| `INotification`, `INotificationHandler<T>` | `IEvent`, `IEventHandler<T>`; a handler of `INotification` receives every notification |
| `ISender`, `IPublisher`, `IMediator` | `IDispatcher`, scoped, and the scope must have a caller |
| `IPipelineBehavior<,>` | One Sinew behavior, `MediatRPipeline<,>`, runs the registered chain; the first registered is outermost |
| `AddBehavior`, `AddOpenBehavior` | Open generics registered in the container, in call order |
| Generic handlers | Closed at build time over the closed message types written in the project |
| `NotificationPublisherType` | `ForeachAwaitPublisher` is the sequential strategy, `TaskWhenAllPublisher` the parallel one |

## What does not compile

These MediatR members have no public member in the compatibility package, so code that uses them fails to compile instead of misbehaving. Source: `src/Sinew.Compat.MediatR/README.md`, checked against the package sources.

| MediatR feature | What to do |
|---|---|
| `Send(object)`, `Publish(object)` | Not built. Dispatch the typed message. |
| `IStreamRequest<T>`, `IStreamRequestHandler<,>`, `IStreamPipelineBehavior<,>`, `CreateStream` | Move the route to a native stream query (`IStreamQuery<T>`, `IDispatcher.StreamAsync`). |
| `IRequestPreProcessor<>`, `IRequestPostProcessor<,>` | Write a behavior, or use native `IBeforeHandler<>` and `IAfterHandler<,>` after moving the route. |
| `IRequestExceptionHandler<,,>`, `IRequestExceptionAction<,>` | Catch in a behavior, or handle the failure at the call site. |
| `INotificationPublisher`, `NotificationHandlerExecutor`, custom publishers | Not built. `NotificationPublisherType` accepts only the two built-in publishers and throws for anything else. |
| `AddMediatR`, `RegisterServicesFromAssembly*`, `LicenseKey`, `AutoRegisterRequestProcessors`, `TypeEvaluator`, `RequestExceptionActionProcessorStrategy` | Delete. `UseMediatRCompatibility` replaces `AddMediatR`. |
| `MediatR.Contracts` as a separate package | Use `Sinew.Abstractions`. |

## Differences you will notice

- **A caller is required.** A dispatch in a scope with no caller throws `DispatchFailedException` with the code `no-caller-context`.
- **Handlers are found at build time.** A request with no handler, or with two, is a build error (`SNW0001`, `SNW0002`), not a runtime exception. Handlers in assemblies loaded at run time are not seen.
- **Notification handlers run in type-name order**, not registration order. Sequential publishing stops at the first failure, as in MediatR. `TaskWhenAllPublisher` runs every handler to completion in its own scope and rethrows the failures afterwards.
- **Behaviors run after access and validation**, and only for MediatR-shaped requests. A logging behavior no longer sees a request that was denied.
- **Behavior constraints** are honoured by the container. A request that does not satisfy a constraint skips the behavior.
- **`RequestHandlerDelegate<T>` takes an optional token** (the MediatR 13 shape), so `next()` and `next(ct)` both compile. A delegate built by hand with a parameterless lambda, usually in a behavior unit test, needs `_ =>`. The recommended analyzers report `next()` in a method that has a token as CA2016; the call is still correct because the caller token is passed on.
- **Types.** `IRequest<T>` is invariant (MediatR declares it covariant). `MediatR.Unit` and `Sinew.Unit` are different types; a file that imports both namespaces must alias one.
- **HTTP status of a request with no response.** `Sinew.AspNetCore` answers 204 for a native `ICommand`. A MediatR `IRequest` is an `IRequest<MediatR.Unit>`, so it is mapped with `MapCommand<TRequest, Unit>` and answers 200 with an empty JSON object, because the adapter recognises `Sinew.Unit` only and does not reference the compatibility package. Move the route to a native `ICommand` when the client expects 204.
- **Lifetimes.** `MediatRServiceConfiguration.Lifetime` is accepted and ignored. Handlers are scoped by default; put `[HandlerLifetime(HandlerLifetime.Singleton)]` or `Transient` on a handler class to change one. MediatR registers handlers as transient by default, so a handler that kept state in a field now shares it for the life of the scope unless it is marked transient.
- **Generic handlers are closed at build time.** A generic handler gets a route for each closed request type whose name is written in the project, such as `new Create<Product>(...)`. A closed type that only type inference produces, or that is written in another project, has no route and the dispatch fails with `route-not-found`. A generic handler for a bare `TRequest` is a build error (`SNW0007`); one that no request closes is reported (`SNW0008`).
- **Not Native AOT compatible.** Behaviors are open generics closed by the container at run time. The native packages are separate.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `DispatchFailedException`, code `no-caller-context`, on the first `Send` | The scope has no caller | Call `ICallerContextAccessor.Set(CallerContext.System("reason"))` in a console or worker. In a web host, call `app.UseSinewCaller()` for controllers and hand-written endpoints; an unauthenticated request still has no caller |
| Scope validation error when resolving `IMediator` | `IMediator` is scoped and was injected into a singleton | Create a scope with `IServiceScopeFactory`, or make the consumer scoped |
| Build error `SNW0001` or `SNW0002` | A request has no handler, or two | Add the handler or remove the duplicate |
| `route-not-found` for a generic request | The closed type is not written in the project that holds the handler | Write the closed type there, or use a non-generic request |

## Security considerations

Routes without `[Access]` are internal: reachable through `IDispatcher` in the same process, and nothing else. Migrated MediatR requests have no `[Access]`, so exposing one over HTTP or a broker means moving it to a native route and declaring access. See the [access guide](/guide/security/access). The compatibility package adds no permission model of its own.

## Limits and non-goals

- The list under [What does not compile](#what-does-not-compile) is the whole known gap.
- Native AOT is not claimed for the compatibility package.
- No performance claim is made for migrated code.

## Next steps

- [Getting started](/introduction/getting-started) for the native interfaces.
- [Handlers](/guide/handlers/) and [middleware](/guide/handlers/middleware) for native hooks and behaviors.
- [Testing](/guide/testing) for `Sinew.Testing`.

## Related

- Package README: `src/Sinew.Compat.MediatR/README.md`; sample: `samples/Migration.FromMediatR`
- [Choosing Sinew](/introduction/choosing)
- [MediatR vs Sinew](/introduction/mediatr-vs-sinew) and [MediatR alternatives for .NET](/introduction/mediatr-alternative)
