---
title: Migrating from Mediator.Net
description: Move a Mediator.Net codebase to Sinew's native handlers, with the concepts mapped, the pipeline and registration changes explained, and the gaps named.
type: guide
area: introduction
verified: 29dc43b
---

# Migrating from Mediator.Net

::: info Status
Built. Tested on .NET 10 and .NET 11: every Sinew member this page names, through the compiled samples in `samples/DocSamples`. Not built: a compatibility package for Mediator.Net (there is one for MediatR only), a tool that rewrites handlers, and Native AOT for anything that still references Mediator.Net. Tried once, on an open-source Mediator.Net solution with 86 handlers (see [What was tried](#what-was-tried)). Not verified: a production Mediator.Net solution moved end to end, and any database-backed or HTTP behaviour of the tried solution. Everything this page says about Mediator.Net comes from its public documentation and was not re-checked against your version.
:::

Mediator.Net and Sinew both put an in-process mediator in front of handlers. Sinew adds an access check on every route, build-time handler discovery and, if you want it, a durable outbox. There is no `Sinew.Compat` package for Mediator.Net, so you move handler by handler to the native interfaces. This page shows the mapping and the order. If you also use MediatR, see [Migrating from MediatR](/introduction/from-mediatr), which does have a compatibility package.

## Prerequisites

- **`net10.0` or later.** Sinew needs it (`Sinew.Abstractions` also targets `netstandard2.0`, so contracts alone can stay on an older target, see [target frameworks](/introduction/target-frameworks)). Raise every `Microsoft.Extensions.*` reference to 10.x before you add Sinew: an older `Microsoft.Extensions.DependencyInjection` next to Sinew's gives a `CS0433` error for `ServiceCollection`.
- A solution that builds today, with tests for the handlers you will move. The tests are how you find a changed behaviour. [`Sinew.Testing`](/guide/testing) (`TestHost`, `FakeDispatcher`) runs the real pipeline for them; a test that builds a `MediatorBuilder` has to be rewritten, not edited.
- Messages you can change. Sinew's interfaces go on your message types. If they live in a package you cannot change, see [Messages you do not own](#messages-you-do-not-own).
- A way to give every scope a caller. Sinew denies a dispatch in a scope that has no caller. `Sinew.AspNetCore` sets the caller for its `MapCommand` and `MapQuery` endpoints from the authenticated user. `app.UseSinewCaller()` does the same for MVC controllers and hand-written endpoints ([HTTP endpoints](/guide/http#controllers-and-hand-written-endpoints)). A console program or a worker sets one itself with `ICallerContextAccessor.Set`. Choose the caller on purpose. A blanket `CallerContext.System(...)` for every request means every route runs as the system, which an internet-facing host should not do without a reason ([access](/guide/security/access)).
- A read of [Differences you will notice](#differences-you-will-notice).

## Concept mapping

| Mediator.Net | Sinew |
|---|---|
| `IMediator.SendAsync(command)` | `IDispatcher.SendAsync` of an `ICommand<T>`, or `TrySendAsync` to get expected failures back as a value |
| `IMediator.RequestAsync<TRequest, TResponse>(request)` | `IDispatcher.SendAsync` of an `IQuery<T>`. A query changes nothing; a command may |
| `IMediator.PublishAsync(event)` | `IDispatcher.PublishAsync` of an `IEvent` (in process) or an `IIntegrationEvent` (staged in the outbox) |
| `ICommand`, `IEvent`, `IRequest`, `IResponse` marker interfaces | `ICommand<T>`, `IQuery<T>`, `IEvent`, `IIntegrationEvent`. A command that returns nothing is a plain `ICommand` |
| `ICommandHandler<TCommand>`, `IRequestHandler<TRequest, TResponse>` with `Handle(IReceiveContext<T>, CancellationToken)` | `ICommandHandler<,>`, `IQueryHandler<,>` with `HandleAsync(message, ct)` returning `ValueTask` |
| `IEventHandler<TEvent>` | `IEventHandler<T>`. Handlers run in type-name order |
| `IReceiveContext<T>.Message` | The message argument. The caller is the injectable `ICallerContext`. An in-process handler has no message ID or other envelope data |
| `context.PublishAsync(...)` inside a handler | Inject `IDispatcher`, or stage an integration event through the outbox |
| Pipes (`ConfigureCommandReceivePipe`, global pipe) | Behaviors (`IBehavior<,>`, `[Use]`, `[assembly: ApplyBehavior]`) and hooks (`IBeforeHandler<T>`, `IAfterHandler<,>`, `IFinallyHandler<T>`) for commands and queries. See [middleware](/guide/handlers/middleware). Event routes have no behaviors or hooks: `ConfigureEventReceivePipe` has no equivalent, and `ApplyBehavior` over a namespace with only events does nothing and is reported as a warning (`SNW0017`). Log inside the handler or at the publisher |
| `IPipeSpecification<TContext>` | A behavior. `BeforeExecute` is code before `next`, `AfterExecute` code after it, `OnException` a `catch`, `ShouldExecute` a check on the message type or a constraint, and `context.Result` the returned value. A global pipe becomes one `[assembly: ApplyBehavior]` with an `Order`, and applies per project: a test project with its own routes needs its own |
| `MediatorBuilder` and `RegisterHandlers(assembly)` | `AddSinew()` and the generated `Add{Project}Module()`, which the source generator writes from the handlers it finds at build time |
| Handlers resolved from Autofac or the container | The Microsoft container. Handlers are scoped by default; `[HandlerLifetime]` changes one. Autofac can stay: register Sinew in a `ServiceCollection` and call `builder.Populate(services)` |

## Order of work

1. **Take an inventory.** List every message type, its handler, the pipes it passes through, and whether anything publishes events from inside a handler. For every call site, note the response type it asks for: `RequestAsync<TRequest, TResponse>` lets the caller choose, and a call that disagrees with its handler fails at run time.
2. **Add Sinew next to Mediator.Net.** Both can live in one solution. Do not put a message type in both. `IMessage`, `ICommand`, `IEvent`, `ICommandHandler` and `IEventHandler` exist in both libraries, so a file with both `using` lines is ambiguous: drop the Mediator.Net one from migrated files, or use an alias.
3. **Move one route.** Start with a query: it has no side effects, so the test is simple. Define the record as `IQuery<T>` and the handler as `IQueryHandler<,>`:

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

4. **Move a command.** A command that Mediator.Net sent and that changes state becomes an `ICommand<T>` with an `[Access]` attribute that says who may call it:

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp}

5. **Move events.** An event handler becomes an `IEventHandler<T>`:

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

6. **Rewrite each pipe as a behavior or hook** and keep the order, using the `IPipeSpecification` row above. See [what the pipeline runs](/guide/handlers/middleware).
7. **Register and run.** Register Sinew and call each generated module method:

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp}

   Then give the scope a caller before the first dispatch. A web host does this per request; a program that is its own entry says who it runs as:

<<< @/../samples/DocSamples/GettingStarted.cs#run{csharp}

8. **Delete the Mediator.Net registration** when the last handler has moved.

## Messages you do not own

If the message types are in a package you cannot change, such as a shared contracts package built on Mediator.Net, you cannot add Sinew's interfaces to them. Write generic wrapper records that carry the legacy message, for example `LegacyCommand<TMessage, TResult>` as an `ICommand<TResult>`, `LegacyRequest<TMessage, TResult>` as an `IQuery<TResult>` and `LegacyEvent<TMessage>` as an `IEvent`, and one handler class per message over the closed wrapper. Each closed wrapper type is its own route. The costs: a wrapper per dispatch, no compile-time tie between a request and its result type, and Mediator.Net stays referenced by the solution. Better, where you can: move the contracts into a project that references `Sinew.Abstractions`.

## Differences you will notice

- **A caller is required.** A dispatch in a scope with no caller throws `DispatchFailedException` with the code `no-caller-context`. Mediator.Net has no such check.
- **Access is declared on the route.** A route without `[Access]` is internal: reachable through `IDispatcher` in the same process and nothing else. Sinew's manifest check fails a build that widens access.
- **Handlers are found at build time.** A message with no handler or two handlers is a build error (`SNW0001`, `SNW0002`), not a runtime exception, for the messages and closed generic messages written in the project being built. A project that only dispatches a message, such as the web project, gets no build error for a message nobody handles; it fails with `route-not-found` at run time. Handlers in assemblies loaded at run time are not seen.
- **Commands and queries are different kinds.** Mediator.Net's request/response pair maps to a query when it reads and to a command when it writes. Decide per message.
- **Events run in type-name order**, not registration order. Sequential publishing stops at the first failure; the parallel strategy runs every handler and rethrows the failures afterwards.
- **Behaviors run after access and validation.** A logging pipe that used to see a rejected message no longer does.
- **A command with no result returns `Unit`.** A behavior with no constraint on `TResult` runs on such a route and gets `Unit` as its result. A constraint on `TResult` filters routes, so a behavior constrained to your own result type skips commands without a result ([middleware](/guide/handlers/middleware)).
- **Expected failures can be values.** `TrySendAsync` returns a `DispatchResult` for denied, invalid or not found, which you map to an HTTP problem response, instead of throwing.

## What was tried

The guide was followed once on an open-source Mediator.Net solution, a chat service with 86 handlers (38 commands, 25 requests, 23 events) and a web API of nine controllers. Its messages live in a binary NuGet package, so the wrapper approach above was used. The core library builds with no errors, and its unit tests pass (11 of 11, up from 5 before the move). The global pipe of five specifications became five behaviors, and about 150 integration test call sites moved to `IDispatcher`; a script checked that every one matches a handler, except two endpoints that had no handler before either.

The limits: the database-backed integration tests and the web API were built but not run, because they need MongoDB; the HTTP path is unverified. Event routes lost the timing and logging of the old event pipe. Two other modules stayed on Mediator.Net. Event ordering with several handlers, context passing between pipes and request handlers with several results were not exercised.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `DispatchFailedException`, code `no-caller-context` | The scope has no caller | Set one in a console or worker; a web host sets it per request |
| Build error `SNW0001` or `SNW0002` | A message has no handler, or two | Add the handler or remove the duplicate |
| Build warning `SNW0017` | An event pipe was moved to `[assembly: ApplyBehavior]` over an event namespace, and events have no behaviors | Move the code into the event handler or the publisher |
| `route-not-found` | The handler is in an assembly Sinew did not see at build time, or nothing handles the message | Reference the project that holds it, and call its generated module method, or add the handler |
| `CS0433` for `ServiceCollection` | An older `Microsoft.Extensions.DependencyInjection` is referenced | Move every `Microsoft.Extensions.*` reference to 10.x |
| A handler sees an unexpected scope | Handlers are scoped by default | Mark a stateless one `[HandlerLifetime(HandlerLifetime.Singleton)]` |

## Security considerations

Migrated messages have no `[Access]`, so they are internal until you declare who may call them. Exposing one over HTTP or a broker means writing the access rule first. See the [access guide](/guide/security/access).

## Limits and non-goals

- No compatibility package, no rewriting tool and no performance claim for migrated code.
- Behaviours of Mediator.Net that this page does not name (for example its specific pipe ordering rules or ASP.NET Core helpers) were not compared. Run your tests.
- Nothing here was verified against a production Mediator.Net solution.

## Related

- [Testing](/guide/testing)
- [Target frameworks](/introduction/target-frameworks)

- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from MassTransit](/introduction/from-masstransit)
- [Getting started](/introduction/getting-started)
- [Choosing Sinew](/introduction/choosing)
