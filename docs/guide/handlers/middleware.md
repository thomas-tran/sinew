---
title: Middleware
description: "Behaviors and before, after and finally hooks, how the source generator weaves them into each route, and how to apply them."
type: concept
area: dispatch
verified: 5457b84
---

# Middleware

Middleware is code that runs around or beside a handler: timing, caching, auditing, loading and checking data before a handler runs, and recording the outcome afterwards. Sinew has behaviors (around the whole route), before hooks, after hooks and finally hooks. The source generator weaves them into each route at build time, so a route pays only for the middleware that applies to it.

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Features that are not built are listed under [Limits and non-goals](#limits-and-non-goals).

::: info Status
Built. Tested on .NET 10 and .NET 11: behaviors, stream behaviors, before, after and finally hooks, `[Use]` and `[assembly: ApplyBehavior]`. Not built: exception handlers and actions, after-commit hooks, a unit of work, `[Order]`, a global behavior list. Decision record: [ADR S2](/adr/S2-struct-next-pipeline).
:::

## Quick start

A behavior that times every route in a namespace, and the one line that applies it:

<<< @/../samples/DocSamples/Middleware.cs#timing{csharp}

<<< @/../samples/DocSamples/Middleware.cs#apply-behavior{csharp}

`next` is a small struct rather than a delegate. Call `next.InvokeAsync(message, ct)` at most once; not calling it short-circuits the route.

A before hook that refuses to cancel a shipped order:

<<< @/../samples/DocSamples/Middleware.cs#cancel-hooks{csharp}

The hook needs no registration. The generator finds it and adds it to the `CancelOrder` route.

## The middleware kinds

| Kind | Interface | When it runs | E-commerce use |
|---|---|---|---|
| Behavior | `IBehavior<TMessage, TResult>` | Around everything after it; can short-circuit | Response caching for `GetProduct`, timing, a fraud check |
| Before hook | `IBeforeHandler<TMessage>` | Immediately before the handler | Reject `CancelOrder` once shipped |
| After hook | `IAfterHandler<TMessage, TResult>` | After the handler returns | Write an audit entry |
| Finally hook | `IFinallyHandler<TMessage>` | After everything else, on success or failure | Record the outcome of a courier booking |
| Stream behavior | `IStreamBehavior<TQuery, TItem>` | Around a streamed query | Token budget on the shopping assistant |

Stream behaviors are covered in [streaming](/guide/handlers/streaming) and publish strategies in [events](/guide/handlers/events). Validation, access checks and resource authorization are fixed pipeline stages, not middleware you write; see [validation](/guide/handlers/validation).

## The pipeline

Every route runs the same fixed stages:

```text
Telemetry → Admission → Access → Validation → Resource authorization → Behaviors → Before hooks → Handler → After hooks → Finally hooks
```

Behaviors wrap the before hooks, the handler and the after hooks. A behavior that does not call `next` stops everything inside it. The local pipeline has no transaction, so nothing is rolled back when a stage throws.

## Behaviors

A behavior receives the message and a `Next<TMessage, TResult>` continuation. Call `next` to continue, or return without calling it to short-circuit. A behavior must be an open generic class with exactly two type parameters (message and result). A constraint on either parameter limits the routes it can be applied to.

### Short-circuit: response caching

`ResponseCache` is constrained to `ICacheableQuery`, so it can only be applied to messages that implement it. `[Use]` on the message selects it for that route:

<<< @/../samples/DocSamples/Middleware.cs#response-cache{csharp}

<<< @/../tests/DocSamples.Tests/MiddlewareTests.cs#test-cache{csharp}

The sample cache is a dictionary with no size limit. A real service would use a bounded cache.

### Depending on runtime state

Which behaviors a route has is fixed at build time. What a behavior does can depend on runtime state, here a rules object that can switch the check off:

<<< @/../samples/DocSamples/Middleware.cs#fraud-check{csharp}

Throwing `DispatchFailedException` from a behavior produces the same expected failure as a handler would: `TrySendAsync` returns it as a value of kind `Denied`.

### Behavior rules

- **Call `next` at most once.**
- **Do not catch and swallow exceptions** from `next` to hide failures.
- **Pass `ct` through.**

## Hooks

### Before hooks and `HookResult`

A before hook returns a `HookResult`:

| Result | Effect |
|---|---|
| `HookResult.Continue` | Run the next before hook, then the handler |
| `HookResult.Stop(result)` | Skip the handler and return `result` (use `null` for commands without a result) |
| `HookResult.NotFound(detail)` | Skip the handler; the target does not exist |
| `HookResult.Invalid(detail)` | Skip the handler; the request is invalid in the current state |
| `HookResult.Forbidden(detail)` | Skip the handler; the caller may not act on this resource |

`Stop` is useful for idempotent shortcuts. `SkipAlreadyCancelled` in the sample above returns `Stop(null)` for an order that is already cancelled:

<<< @/../tests/DocSamples.Tests/MiddlewareTests.cs#test-stop{csharp}

How a hook result reaches the caller:

| Result | `TrySendAsync` | `SendAsync` |
|---|---|---|
| `Stop(result)` | `IsSuccess`, `Value = result` | Returns `result` |
| `NotFound` | `FailureKind.NotFound` | Throws `DispatchFailedException` |
| `Invalid` | `FailureKind.Invalid` | Throws `DispatchFailedException` |
| `Forbidden` | `FailureKind.Denied` | Throws `DispatchFailedException` |

### After hooks

After hooks run after the handler returns and receive its result. There is no transaction, so a write an after hook makes is not atomic with the handler's writes.

<<< @/../samples/DocSamples/Middleware.cs#after-hook{csharp}

### Finally hooks

Finally hooks always run, after the after hooks on success or after a failure. They receive the exception that ended the dispatch, or `null`. A finally hook does not replace the original outcome.

<<< @/../samples/DocSamples/Middleware.cs#finally-hook{csharp}

### Ordering

Hooks of the same kind run in the order of their full type name. There is no `[Order]` attribute for hooks. Name the types accordingly, or better, do not depend on the order. The first before hook that returns anything but `Continue` stops the rest.

## Applying middleware

Hooks apply to the message in their type arguments: a closed hook (`IBeforeHandler<CancelOrder>`) applies to that message, and a hook written for an interface applies to every message that implements it. They are discovered by the generator and need no registration.

Behaviors are applied in two ways, both resolved at build time:

| How | Syntax | Applies to |
|---|---|---|
| Attribute | `[Use(typeof(FraudCheck<,>), Order = 300)]` on a message | That route |
| Assembly | `[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "...", Order = 200)]` | Every route whose message is in the namespace |

A constraint on the behavior filters the routes it can apply to: a base type or interface, `class`, `struct`, `unmanaged` or `new()`, on `TMessage` or on `TResult`. An assembly-wide behavior is skipped on a route that does not satisfy its constraints. A command without a result has the result type `Unit`. A nullable annotation does not exclude a route: a behavior with `where TResult : class` applies to a query that returns `string?`, and the compiler reports its nullability warning in the generated code. Behaviors and hooks run on command, query and stream routes only: an event route runs telemetry, admission, access and the handlers, so `ApplyBehavior` over a namespace where it matches only events never runs, and the build warns (SNW0017). `[Use]` on a message that does not satisfy the constraint is a build error (SNW0012).

### Ordering

1. The fixed stages before behaviors run first.
2. Behaviors run in ascending `Order`. Lower runs further out: `Timing` at 100 wraps `TenantAudit` at 200, which wraps `FraudCheck` at 300.
3. The before hooks, the handler and the after hooks run inside the innermost behavior.

Leave gaps (100, 200, 300) so later behaviors can slot in.

<<< @/../tests/DocSamples.Tests/MiddlewareTests.cs#test-behavior-order{csharp}

## Equivalents in MediatR

| Sinew | MediatR |
|---|---|
| `IBehavior<TMessage, TResult>` | `IPipelineBehavior<TRequest, TResponse>` |
| `IBeforeHandler<TMessage>` | `IRequestPreProcessor<TRequest>` |
| `IAfterHandler<TMessage, TResult>` | `IRequestPostProcessor<TRequest, TResponse>` |
| `IStreamBehavior<TQuery, TItem>` | `IStreamPipelineBehavior<TRequest, TResponse>` |

MediatR resolves behaviors at runtime from DI, so a missing registration silently removes a behavior. Sinew weaves them at build time.

## Failure behaviour

| Where the exception is thrown | Effect |
|---|---|
| Behavior, before `next` | The rest of the pipeline never runs; the exception reaches the caller |
| Before hook or handler | After hooks do not run; finally hooks run; the exception reaches the caller |
| After hook | Finally hooks run; the exception reaches the caller |
| Finally hook | The failure is logged and does not replace the original outcome |

`DispatchFailedException` is an expected failure and `TrySendAsync` returns it as a value. Any other exception reaches `SendAsync` unchanged and `TrySendAsync` maps it to `FailureKind.Error`.

## Testing

The test host runs the generated pipeline, so a test proves that the middleware is woven into the route. The tests above use `TestHost.SendAsync` and `TrySendAsync`. Middleware classes are plain classes, so you can also unit-test them with a hand-written `next`.

## Limits and non-goals

- No global behavior list (`o.Behaviors.Add`) and no `[Order]` attribute. Order is fixed by the generator: see [applying middleware](#applying-middleware).
- No transactions around local handlers and no `IAfterCommit` hooks. For durable work use the outbox: [outbox and relay](/guide/messaging/outbox-and-relay).
- No `IExceptionHandler` or `IExceptionAction` types. Catch inside a behavior and return a result, or rethrow.
- `sinew explain` prints the route and its pipeline from the manifest: see [diagnostics](/guide/diagnostics).
- `Sinew.Compat.MediatR` maps MediatR pipeline types to these interfaces for migration; see [migrating from MediatR](/introduction/from-mediatr).

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `error SNW0011` | `[Use]` names a type that is not an open generic behavior with two type parameters | Use `typeof(Timing<,>)` |
| `error SNW0012` | The message does not satisfy the behavior's constraints | Relax the constraint or remove `[Use]` |
| `warning SNW0017` | The `Namespace` of `[assembly: ApplyBehavior]` leaves the behavior only events, which have no behaviors | Put the code in the event handler, or name a namespace with commands or queries |
| A behavior never runs | Its constraints exclude the message, or it is not applied by `[Use]` or `ApplyBehavior` | Check the applied list in `sinew explain` |

## Security considerations

Admission, access and validation run before behaviors, so a behavior never sees a message the caller may not send. A behavior that logs messages must not log secrets: the message is passed whole.

## Compare and choose

Use a behavior for cross-cutting work around the handler. Use a before hook for a check that stops a message. Use a finally hook for cleanup that must run.

## Related

- [Handlers](/guide/handlers/)
- [Validation](/guide/handlers/validation)
- [Error handling](/guide/handlers/error-handling)
- [Streaming](/guide/handlers/streaming)
