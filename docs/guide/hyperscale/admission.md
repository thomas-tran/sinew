---
title: Admission and deadlines
description: The two admission checks that are built, the nesting limit and the caller deadline, and the load-shedding features that are not.
type: concept
area: operations
verified: 5457b84
---

# Admission and deadlines

::: info Status
Built. Tested on .NET 10 and .NET 11: the nesting-depth check, the caller deadline check and the HTTP deadline taken from the request timeout. Verified against: unit and endpoint tests (`EndpointDeadlineTests`). Not built: adaptive concurrency, priority shedding, `[Admission]` and `[RateLimit]` attributes, tenant fairness, consumer-side rate limits and the `Admission` configuration section. The earlier version of this page described them as features. See [admission control design](/design/admission-control) for the plan.
:::

Admission is the first check every dispatch passes, before access and before any handler runs. In the code it rejects a dispatch that is nested too deep or whose caller deadline has passed. Use it to stop recursion bugs and to avoid work nobody is waiting for.

## Definition

Admission is the gate stage that rejects a dispatch before it counts as in flight. A deadline is the time in `ICallerContext.Deadline` after which the caller no longer waits.

## Context

The gate (`Gate.Evaluate`) runs for every dispatch. It runs the admission checks, then the access checks. A rejection comes back as a failure (a stream route throws it as an exception). Messages from a transport are not dispatches and are not shed here.

## Concepts

### Nesting depth

A handler may dispatch from inside a handler. `SinewOptions.MaxNestingDepth` (default 16, minimum 1) limits how deep. At the limit the dispatch fails with `FailureKind.Error`, code `max-nesting-depth`, and the text `Handlers dispatched 16 levels deep. Look for a handler that dispatches itself, or raise SinewOptions.MaxNestingDepth.`

### Deadlines

If the caller has a deadline and it is not later than now, the dispatch fails with `FailureKind.Shed`, code `deadline-expired`, message `The caller deadline has passed.` No handler runs. Over HTTP this is 504; other shed failures map to 503.

The ASP.NET Core binding sets the deadline from the request timeout that applies to the endpoint. It does so only when the request timeout middleware is running: a policy without `UseRequestTimeouts()` does nothing. It reads `WithRequestTimeout(TimeSpan)`, `[RequestTimeout]`, `WithRequestTimeout("name")` and the default policy, and honours `[DisableRequestTimeout]`.

## How it works

1. The endpoint reads the request timeout and sets `Deadline` on the caller.
2. The gate checks nesting depth, then the deadline, with the dispatcher's `TimeProvider`.
3. A rejection fails the dispatch before it counts as in flight.
4. Deadlines stop at the outbox: a staged message does not inherit the request deadline.

No diagram is provided; the flow is four steps.

## Using it

Configure an ASP.NET Core request timeout and attach it to an endpoint with `WithRequestTimeout`. The test `tests/Sinew.AspNetCore.Tests/EndpointDeadlineTests.cs` shows an explicit timeout and a named policy. In tests, `TestCaller.WithDeadline(caller, deadline)` sets a deadline.

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `SinewOptions.MaxNestingDepth` | 16 | 1 and up | Deepest nested dispatch |
| ASP.NET Core request timeout policy | none | any `TimeSpan` | Becomes the caller deadline |

## Behaviour under failure

| Failure | What the framework does | What you see | What you do |
|---|---|---|---|
| Deadline passed at the gate | Rejects with `deadline-expired` | HTTP 504, `FailureKind.Shed` | Raise the timeout or speed up the caller |
| Nested too deep | Rejects with `max-nesting-depth` | `FailureKind.Error` | Remove the recursion or raise the limit |
| Timeout policy without middleware | No deadline is set | Handlers see no deadline | Call `UseRequestTimeouts()` |

## Security considerations

The gate runs access checks after admission and fails closed: no caller, a caller kind that is not allowed, or a missing policy evaluator all reject.

## Limits and non-goals

- No per-route concurrency limit, shed level, priority or rate limit exists. Use ASP.NET Core rate limiting at the edge.
- Sinew writes no `Retry-After` header for shed requests. It writes one only for an idempotency key still in progress.
- Under load a consumer slows down only through `MaxInFlight`; there is no consumer-side shedding.
- No throughput or latency target is measured.

## Operations

`sinew.dispatch.duration` (unit `s`, tags `sinew.route`, `sinew.outcome`) records rejected dispatches too. There are no admission metrics.

## Compare and choose

For overload protection today, use ASP.NET Core rate limiting and request timeouts around the endpoint, and `Microsoft.Extensions.Resilience` on outbound calls. Neither is part of Sinew.

## Related

- [Admission control design](/design/admission-control)
- [HTTP endpoints](/guide/http)
- [Observability](/guide/observability)
