# Middleware

Middleware is code that runs around or beside a handler: timing, caching, auditing, loading and checking data before a handler runs, and recording the outcome afterwards. Sinew has behaviors (around the whole route), before hooks, after hooks and finally hooks. The source generator weaves them into each route at build time, so a route pays only for the middleware that applies to it.

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Exception handlers, exception actions, after-commit hooks, transactions, the `[Order]` attribute, a global behavior list and `dotnet sinew explain` are designed but not built; see [Planned, not yet available](#planned-not-yet-available).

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

Behaviors wrap the before hooks, the handler and the after hooks. A behavior that does not call `next` stops everything inside it. Today there is no transaction, so there is nothing to roll back when a stage throws.

## Behaviors

A behavior receives the message and a `Next<TMessage, TResult>` continuation. Call `next` to continue, or return without calling it to short-circuit. A behavior must be an open generic class with exactly two type parameters (message and result). A constraint on `TMessage` limits the routes it can be applied to.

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

After hooks run after the handler returns and receive its result. There is no transaction yet, so a write an after hook makes is not atomic with the handler's writes.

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

A constraint on the behavior filters the routes it can apply to. `[Use]` on a message that does not satisfy the constraint is a build error (SNW0012).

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

## Planned, not yet available

::: warning Planned, not yet available
Nothing in this section exists in the code. It is the intended design, fenced as `text`.
:::

**Global behaviors and `[Order]` on hooks.** `o.Behaviors.Add(typeof(Timing<,>), order: 100)` and `[Order(-100)]` on hook classes:

```text
builder.Services.AddSinew(o => o.Behaviors.Add(typeof(Timing<,>), order: 100));

[Order(-100)]
public sealed class OrderMustExist(OrdersDb db) : IBeforeHandler<CancelOrder> { }
```

**Transactions and after-commit hooks.** With a unit of work, before hooks, the handler and after hooks would run in one transaction, and `IAfterCommit<TMessage, TResult>` hooks would run once it committed:

```text
public sealed class PushOrderStatus(IHubContext<OrderStatusHub> hub)
    : IAfterCommit<PlaceOrder, OrderReceipt> { }
```

**Exception handlers and actions.** `IExceptionHandler<TMessage, TResult, TException>` would return a fallback result; `IExceptionAction<TMessage, TException>` would run a side effect and rethrow:

```text
public sealed class FlatRateWhenCarrierTimesOut(IShippingRates rates)
    : IExceptionHandler<QuoteShipping, ShippingQuote, TimeoutRejectedException> { }
```

**Manifest and `explain`.** The per-route pipeline would be recorded in the manifest and printed with `dotnet sinew explain PlaceOrder`.

**Compatibility.** `Sinew.Compat.MediatR` is not built.

## Related

- [Handlers](/guide/handlers/)
- [Validation](/guide/handlers/validation)
- [Error handling](/guide/handlers/error-handling)
- [Streaming](/guide/handlers/streaming)
