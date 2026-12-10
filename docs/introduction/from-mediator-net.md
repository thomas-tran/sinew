---
title: Migrating from Mediator.Net
description: Move a Mediator.Net codebase to Sinew's native handlers, with the concepts mapped, the pipeline and registration changes explained, and the gaps named.
type: guide
area: introduction
verified: 29dc43b
---

# Migrating from Mediator.Net

::: info Status
Built. Tested on .NET 10 and .NET 11: every Sinew member this page names, through the compiled samples in `samples/DocSamples`. Not built: a compatibility package for Mediator.Net (there is one for MediatR only), a tool that rewrites handlers, and Native AOT for anything that still references Mediator.Net. Not verified: a real Mediator.Net solution moved end to end. This guide has not been tried on a real solution. Everything this page says about Mediator.Net comes from its public documentation and was not re-checked against your version.
:::

Mediator.Net and Sinew both put an in-process mediator in front of handlers. Sinew adds an access check on every route, build-time handler discovery and, if you want it, a durable outbox. There is no `Sinew.Compat` package for Mediator.Net, so you move handler by handler to the native interfaces. This page shows the mapping and the order. If you also use MediatR, see [Migrating from MediatR](/introduction/from-mediatr), which does have a compatibility package.

## Prerequisites

- A solution that builds today, with tests for the handlers you will move. The tests are how you find a changed behaviour.
- A way to give every scope a caller. Sinew denies a dispatch in a scope that has no caller. A web host sets the caller per request; a console program or worker sets one explicitly.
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
| Pipes (`ConfigureCommandReceivePipe`, `ConfigureEventReceivePipe`, global pipe) | Behaviors (`IBehavior<,>`, `[Use]`, `[assembly: ApplyBehavior]`) and hooks (`IBeforeHandler<T>`, `IAfterHandler<,>`, `IFinallyHandler<T>`). See [middleware](/guide/handlers/middleware) |
| `MediatorBuilder` and `RegisterHandlers(assembly)` | `AddSinew()` and the generated `Add{Project}Module()`, which the source generator writes from the handlers it finds at build time |
| Handlers resolved from Autofac or the container | The Microsoft container. Handlers are scoped by default; `[HandlerLifetime]` changes one |

## Order of work

1. **Take an inventory.** List every message type, its handler, the pipes it passes through, and whether anything publishes events from inside a handler.
2. **Add Sinew next to Mediator.Net.** Both can live in one solution. Do not put a message type in both.
3. **Move one route.** Start with a query: it has no side effects, so the test is simple. Define the record as `IQuery<T>` and the handler as `IQueryHandler<,>`:

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

4. **Move a command.** A command that Mediator.Net sent and that changes state becomes an `ICommand<T>` with an `[Access]` attribute that says who may call it:

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp}

5. **Move events.** An event handler becomes an `IEventHandler<T>`:

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

6. **Rewrite each pipe as a behavior or hook** and keep the order. See [what the pipeline runs](/guide/handlers/middleware).
7. **Register and run.** Register Sinew and call each generated module method:

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp}

   Then give the scope a caller before the first dispatch. A web host does this per request; a program that is its own entry says who it runs as:

<<< @/../samples/DocSamples/GettingStarted.cs#run{csharp}

8. **Delete the Mediator.Net registration** when the last handler has moved.

## Differences you will notice

- **A caller is required.** A dispatch in a scope with no caller throws `DispatchFailedException` with the code `no-caller-context`. Mediator.Net has no such check.
- **Access is declared on the route.** A route without `[Access]` is internal: reachable through `IDispatcher` in the same process and nothing else. Sinew's manifest check fails a build that widens access.
- **Handlers are found at build time.** A message with no handler or two handlers is a build error (`SNW0001`, `SNW0002`), not a runtime exception. Handlers in assemblies loaded at run time are not seen.
- **Commands and queries are different kinds.** Mediator.Net's request/response pair maps to a query when it reads and to a command when it writes. Decide per message.
- **Events run in type-name order**, not registration order. Sequential publishing stops at the first failure; the parallel strategy runs every handler and rethrows the failures afterwards.
- **Behaviors run after access and validation.** A logging pipe that used to see a rejected message no longer does.
- **Expected failures can be values.** `TrySendAsync` returns a `DispatchResult` for denied, invalid or not found, which you map to an HTTP problem response, instead of throwing.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `DispatchFailedException`, code `no-caller-context` | The scope has no caller | Set one in a console or worker; a web host sets it per request |
| Build error `SNW0001` or `SNW0002` | A message has no handler, or two | Add the handler or remove the duplicate |
| `route-not-found` | The handler is in an assembly Sinew did not see at build time | Reference the project that holds it, and call its generated module method |
| A handler sees an unexpected scope | Handlers are scoped by default | Mark a stateless one `[HandlerLifetime(HandlerLifetime.Singleton)]` |

## Security considerations

Migrated messages have no `[Access]`, so they are internal until you declare who may call them. Exposing one over HTTP or a broker means writing the access rule first. See the [access guide](/guide/security/access).

## Limits and non-goals

- No compatibility package, no rewriting tool and no performance claim for migrated code.
- Behaviours of Mediator.Net that this page does not name (for example its specific pipe ordering rules or ASP.NET Core helpers) were not compared. Run your tests.
- Nothing here was verified against a real Mediator.Net solution.

## Related

- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from MassTransit](/introduction/from-masstransit)
- [Getting started](/introduction/getting-started)
- [Choosing Sinew](/introduction/choosing)
