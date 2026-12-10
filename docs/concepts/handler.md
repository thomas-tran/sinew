---
title: Handler
description: What a handler is, how the source generator finds and registers it, and the lifetime and failure rules that apply to the code you write.
type: concept
area: dispatch
verified: 5457b84
---

# Handler

::: info Status
Built. Tested on .NET 10 and .NET 11: command, query, event and stream handlers, handler lifetimes, generic handlers, hooks, behaviors, the analyzer SNW0201 and `Sinew.Testing`. Verified against: the in-process dispatcher and the test host. Not built: `IMessageContext`, pure handlers, a `[Transactional]` unit of work, handler discovery of `IBatchHandler<T>` by the generator. Decision records: [ADR S1](/adr/S1-route-lookup-and-interceptors), [ADR S2](/adr/S2-struct-next-pipeline).
:::

A handler is the class that does the work for one message type. You need it for every command, query and event.

## Definition

A **handler** is a class that implements one handler interface for one message type, takes its dependencies through the constructor and is found by the source generator at build time. See the [glossary](/reference/glossary).

## Context

The [dispatcher](/concepts/dispatcher-and-pipeline) receives a message and calls the handler for it. The generator discovers handlers and registers them in dependency injection, so there is no assembly scanning at run time. Without a generator you would register each handler by hand and find a missing one only when a request fails. With it, a command with no handler is build error SNW0001 and a second handler for a command is SNW0002.

## Concepts

### Interfaces

| Interface | Message | Returns | Handlers per message |
|---|---|---|---|
| `ICommandHandler<TCommand>` | `ICommand` | `ValueTask` | Exactly one |
| `ICommandHandler<TCommand, TResult>` | `ICommand<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IQueryHandler<TQuery, TResult>` | `IQuery<TResult>` | `ValueTask<TResult>` | Exactly one |
| `IEventHandler<TEvent>` | `IEvent` | `ValueTask` | Zero or more |
| `IStreamQueryHandler<TQuery, TItem>` | `IStreamQuery<TItem>` | `IAsyncEnumerable<TItem>` | Exactly one |

`HandleAsync` takes the message and a `CancellationToken` last. An integration event is handled through `IEventHandler<T>` in the consumer, after the message went through the outbox.

### Lifetime

A handler is scoped by default. `[HandlerLifetime]` chooses `Scoped`, `Singleton` or `Transient`. A singleton that takes a scoped service is build error SNW0005, and a disposable transient handler is warning SNW0009.

### Expected and unexpected failures

An expected failure (unknown SKU, unknown cart) is reported by throwing `DispatchFailedException` with a `DispatchProblem`. `TrySendAsync` returns it as a value and `SendAsync` lets it propagate. Any other exception is unexpected: it is not swallowed and becomes `FailureKind.Error`.

## How it works

1. At build time the generator finds each handler and emits one route for its message and a module registration that adds the handler with its lifetime.
2. At run time the route resolves the handler from the scope, runs it after the pipeline stages, and returns its result.
3. A handler runs in the caller's DI scope. It can inject `ICallerContext` and dispatch further messages through `IDispatcher`.

Nothing commits after the handler returns: there is no unit of work in the dispatcher, so a handler that writes to a database calls its own `SaveChangesAsync`. For a message that crosses a process, the outbox and inbox provide the transaction. No diagram applies here; the pipeline around the handler is explained in [dispatcher and pipeline](/concepts/dispatcher-and-pipeline).

## Using it

The smallest handler is a command handler:

<<< @/../samples/DocSamples/Handlers.cs#add-to-cart{csharp}

An event handler reacts to a local event:

<<< @/../samples/DocSamples/Handlers.cs#reserve-stock{csharp}

Register Sinew and the project module once, then dispatch from anywhere that has an `IDispatcher`:

<<< @/../samples/DocSamples/Handlers.cs#quick-start-registration{csharp}

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `[HandlerLifetime]` | `Scoped` | `Scoped`, `Singleton`, `Transient` | DI lifetime of the handler |
| `SinewOptions.MaxNestingDepth` | 16 | 1 or more | Deepest handler-in-handler dispatch |
| `SinewOptions.DefaultPublishStrategy` | `Sequential` | `Sequential`, `Parallel` | How event handlers run without `[PublishStrategy]` |
| `<SinewModuleName>` (MSBuild) | last assembly segment | text | Name of `Add{Name}Module()` |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Handler throws `DispatchFailedException` | Returns or throws the problem | No partial work is rolled back for you | `DispatchProblem` with a kind and code | Handle it as a normal result |
| Handler throws another exception | Reports `FailureKind.Error`; does not swallow | The caller learns it failed | Outcome `error` on `sinew.dispatch.duration` | Fix the bug; see [error handling](/guide/handlers/error-handling) |
| Event handler throws, sequential | Stops; the exception propagates | Later handlers do not run | The original exception | Order handlers or use a hook |
| Event handler throws, parallel | Runs all; throws `AggregateException` | Every handler ran | `AggregateException` | Catch both forms if the strategy can change |
| No handler for a command | Build error SNW0001 | Cannot compile | Diagnostic with a code fix that adds a stub | Add the handler |

## Security considerations

A handler runs only after the access guard allowed the caller, so check ownership of data in a [resource authorizer](/concepts/security-model), not in the handler. Never read identity from the message body; read it from `ICallerContext`. Do not log the message payload.

## Limits and non-goals

Concurrent dispatches in one scope share one nesting counter. A derived record of a handled message reports SNW0001. Handlers for a base type or interface are attached to concrete events in referenced assemblies only; see the known limitations in [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md). Handler instance caching per scope is not built.

## Operations

`sinew.dispatch.duration` records every dispatch by `sinew.route` and `sinew.outcome`. `sinew explain <message>` prints the pipeline of a route. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| One decision per message | A command or query handler |
| Several reactions to one fact | Event handlers |
| Cross-cutting behaviour for many messages | A behavior or hook, see [dispatcher and pipeline](/concepts/dispatcher-and-pipeline) |
| Work that spans services over time | A [saga](/concepts/sagas) |

## Related

- [Handlers guide](/guide/handlers/), [events](/guide/handlers/events), [error handling](/guide/handlers/error-handling)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline)
- [Analyzers reference](/reference/analyzers)

## Next steps

Read [dispatcher and pipeline](/concepts/dispatcher-and-pipeline). To write your first handler, follow the [first tutorial](/introduction/getting-started).
