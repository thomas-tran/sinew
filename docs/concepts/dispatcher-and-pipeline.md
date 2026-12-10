---
title: Dispatcher and pipeline
description: How the dispatcher routes a message to its handler through a fixed pipeline of telemetry, admission, access, validation, behaviors and hooks.
type: concept
area: dispatch
verified: 5457b84
---

# Dispatcher and pipeline

::: info Status
Built. Tested on .NET 10 and .NET 11: `SendAsync`, `TrySendAsync`, `PublishAsync`, `StreamAsync`, the fixed pipeline, behaviors, before, after and finally hooks, events (sequential and parallel) and telemetry. Verified against: unit tests and allocation gates. Not built: adaptive admission, priority shedding and rate limits (only the nesting-depth and deadline checks exist), after-commit hooks, exception handlers, a unit of work. Decision records: [ADR S1](/adr/S1-route-lookup-and-interceptors), [ADR S2](/adr/S2-struct-next-pipeline).
:::

The dispatcher is the service you call to run a message. The pipeline is the fixed list of stages every call passes through before and after the handler. You need both in every Sinew service.

## Definition

The **dispatcher** is the scoped `IDispatcher` service. It finds the **route** for a message type and runs it. A **route** is the generated code for one message: its pipeline stages and its handler. The **pipeline** is the fixed order of stages in a route.

## Context

Callers (an HTTP endpoint, a consumer, a test) depend on `IDispatcher` and a message type, not on a handler class. That lets the framework apply the same checks to every call: a caller is required, the route's access rule is enforced and validation runs before the handler. Without a pipeline each handler would repeat those checks, and one forgotten check would be a hole.

## Concepts

### Send, try-send, publish and stream

| Call | Use for | On an expected failure |
|---|---|---|
| `SendAsync` | A command or query | Throws `DispatchFailedException` |
| `TrySendAsync` | A command or query where failure is a normal result | Returns `DispatchResult` with a `DispatchProblem` |
| `PublishAsync` | An event or an integration event | Sequential: first exception; parallel: `AggregateException` |
| `StreamAsync` | A stream query | Checks run when you start to enumerate |

`PublishAsync` of an integration event never runs local handlers. It stages the event in the outbox; see [outbox](/concepts/outbox).

### The stages

| Order | Stage | What it does |
|---|---|---|
| 1 | Telemetry | Starts the span and the duration measurement. Skipped when nothing listens |
| 2 | Admission | Refuses a call that is too deep or whose caller deadline has passed |
| 3 | Access | Requires a caller, then checks caller kind and policy |
| 4 | Validation | Runs the validators and returns the failure of the first one that fails |
| 5 | Resource authorization | Runs `IResourceAuthorizer<T>` for data-dependent checks |
| 6 | Behaviors | `IBehavior<TMessage, TResult>`, around everything after it |
| 7 | Before hooks | `IBeforeHandler<T>` |
| 8 | Handler | Your code |
| 9 | After hooks | `IAfterHandler<T, TResult>` |
| 10 | Finally hooks | `IFinallyHandler<T>`, on success or failure |

A behavior receives a small struct `Next` instead of a delegate, so continuing the chain does not allocate. Calling `next` at most once is your rule; not calling it short-circuits the route.

## How it works

1. The caller asks the scoped dispatcher to send a message. A scope with no caller is denied (`no-caller-context`).
2. The dispatcher looks up the route by the message's runtime type in a frozen dictionary.
3. The route runs the stages in order. Stages 2 and 3 (up to the caller kind check) are a synchronous gate that allocates nothing when it allows the call. A policy evaluator, validators and a resource authorizer run asynchronously, and only on routes that have them.
4. The handler's result, or the first failure, comes back to the caller as a value or an exception.

Guarantees: the gate fails closed (a missing caller, kind or policy evaluator rejects the call); a rejected call never reaches your code; nothing is committed or rolled back by the dispatcher itself. No diagram is shown because the stage table above is the whole flow and the stage order is the diagram.

## Using it

Run a command and read the typed result:

<<< @/../samples/DocSamples/Handlers.cs#quick-start-caller{csharp}

Add a behavior to time every route in a namespace:

<<< @/../samples/DocSamples/Middleware.cs#timing{csharp}

<<< @/../samples/DocSamples/Middleware.cs#apply-behavior{csharp}

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `SinewOptions.MaxNestingDepth` | 16 | 1 or more | A nested dispatch at this depth fails with `max-nesting-depth` |
| `SinewOptions.DefaultPublishStrategy` | `Sequential` | `Sequential`, `Parallel` | Event handler order when `[PublishStrategy]` is absent |
| `[Access(Policy, Callers)]` | internal route | callers default `User`, `Service`, `Workload` | Access rule of the route |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Token already cancelled | Throws `OperationCanceledException` | No work starts | The exception | Treat as a left caller |
| Dispatch nested too deep | Fails with `FailureKind.Error`, `max-nesting-depth` | Handler not called | The failure, outcome `error` | Remove the recursion or raise the limit |
| Caller deadline passed | Fails with `FailureKind.Shed`, `deadline-expired` | Handler not called | Outcome `shed`; HTTP 504 | Retry with a longer deadline |
| No caller in scope | Denied, `no-caller-context` | Handler not called | Outcome `denied` | Set the caller in the entry adapter |
| Validation fails | Returns `FailureKind.Invalid` with per-field errors | Handler not called | HTTP 400 | Fix the input |
| Handler throws | `FailureKind.Error`; finally hooks still run | Exception not swallowed | Outcome `error` | Fix the handler |

## Security considerations

The gate is where identity and access are enforced. A route without `[Access]` is internal: callable only in process with an established caller. Identity comes only from an entry adapter and never from a message body. See the [security model](/concepts/security-model).

## Limits and non-goals

There is no adaptive concurrency limit, priority shedding or rate limit; `[Admission]` and `[RateLimit]` do not exist. There is no unit of work and no after-commit hook. Concurrent dispatches started at once in one scope share one nesting counter. Measured dispatch cost is on the benchmark pages and names the machine; this page makes no performance claim.

## Operations

`sinew.dispatch.duration` (histogram, seconds) with tags `sinew.route` and `sinew.outcome` (`success`, `error`, `cancelled`, `shed`, `denied`, `invalid`, `not_found`, `conflict`). Subscribe with `AddMeter("Sinew")` and `AddSource("Sinew")`. See the [metrics reference](/reference/metrics) and the [diagnostics guide](/guide/diagnostics).

## Compare and choose

| Need | Use |
|---|---|
| One reusable check on many routes | A behavior with `[assembly: ApplyBehavior]` |
| A check for one message | A before hook |
| Record something after the handler | An after or finally hook |
| Overload protection | Not built; use ASP.NET Core rate limiting at the edge |

## Related

- [Middleware guide](/guide/handlers/middleware), [validation](/guide/handlers/validation), [error handling](/guide/handlers/error-handling)
- [Dispatcher and pipeline design](/design/dispatcher-and-pipeline), [admission control design](/design/admission-control)
- [ADR S2](/adr/S2-struct-next-pipeline)

## Next steps

Read [outbox](/concepts/outbox) for messages that leave the process. To add pipeline stages in code, follow [tutorial 2](/tutorials/add-the-pipeline).
