---
title: Error handling
description: "How expected and unexpected failures reach the caller of a local dispatch, and where consumer failure policies and quarantine are documented."
type: concept
area: dispatch
verified: 5457b84
---

# Error handling

Sinew separates failures into two groups. The local dispatcher has no error policy engine; consumers of transport messages have failure policies (see below). An **expected failure** is part of the contract (a declined card, a missing order, invalid input). It travels as a `DispatchFailedException` from `SendAsync` and as a value from `TrySendAsync`. An **unexpected failure** is a bug or an outage (the gateway is down). It is thrown as it is. The caller decides whether to retry.

::: info Status
Built. Tested on .NET 10 and .NET 11: `DispatchResult`, `DispatchProblem`, `DispatchFailedException`, finally hooks. Consumer failure policies (`IFailurePolicy`) and quarantine are built in `Sinew.Messaging` and documented on [consumer lifecycle](/guide/messaging/consumer-lifecycle). A [circuit breaker](/guide/messaging/consumer-lifecycle#pause-during-an-outage) pauses a consumer. Not built: retry actions on the local dispatcher, fault events.
:::

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI).

## Quick start

The payment gateway sometimes declines a card, which is expected, and sometimes cannot be reached, which is not:

<<< @/../samples/DocSamples/ErrorHandling.cs#authorize-payment{csharp}

The handler contains no retry code and no `try`/`catch`. A decline is thrown as a `DispatchFailedException`, which both dispatch methods treat as an expected failure. A network error is not caught, so it is unexpected:

<<< @/../tests/DocSamples.Tests/ErrorHandlingTests.cs#test-outage{csharp}

<<< @/../tests/DocSamples.Tests/ErrorHandlingTests.cs#test-declined{csharp}

## How failures reach the caller

| What happened | `SendAsync` | `TrySendAsync` |
|---|---|---|
| Success | Returns the result | `IsSuccess`, `Value` |
| An expected failure: a validator, access check, hook or handler produced a `DispatchProblem` | Throws `DispatchFailedException` with `Kind` and `Problem` | `Failure` set to the kind, `Problem` set |
| Any other exception from a behavior, hook or handler | Throws it unchanged | `Failure = FailureKind.Error`, `Problem.Code = "unhandled-exception"`; the message of the exception is not copied into `Problem.Detail` |
| The caller's token is cancelled | `OperationCanceledException` | `OperationCanceledException` (never mapped to a failure) |

`DispatchProblem.Status` gives an HTTP-style status for each kind (400 for `Invalid`, 409 for `Conflict`, 429 for `Shed`). It is a hint for hosts that map failures themselves: `Sinew.AspNetCore` uses its own table, which answers `Shed` with 503, or 504 for an expired deadline ([HTTP endpoints](/guide/http#status-codes-and-problemdetails)). Use `TrySendAsync` when failure is common and `SendAsync` when it is exceptional. A caller can turn a result into a message for the shopper:

<<< @/../samples/DocSamples/ErrorHandling.cs#describe{csharp}

An unexpected failure is also logged by the dispatcher with the route ID, so the details stay out of the response and in the log.

## Finally hooks see the outcome

A finally hook runs on every dispatch and receives the exception that ended it, or `null`. A failure inside a finally hook is logged and does not replace the outcome. See [middleware](/guide/handlers/middleware#finally-hooks).

<<< @/../samples/DocSamples/ErrorHandling.cs#finally-hook{csharp}

## Retrying

There is no retry action and no scheduled retry. A retry is a loop around `SendAsync` in the caller. Each call is a new dispatch: the whole pipeline runs again, including validators, behaviors and hooks, and there is no shared attempt state.

<<< @/../samples/DocSamples/ErrorHandling.cs#retry{csharp}

<<< @/../tests/DocSamples.Tests/ErrorHandlingTests.cs#test-retry{csharp}

Retry only what is safe to repeat. A local dispatch has no idempotency key, so a retry after a timeout can authorize a payment twice if the gateway processed the first request. Do not retry an expected failure: a declined card will be declined again. Retries multiply: three retries inside a caller that is itself retried by its own caller is nine calls to the gateway. For outbound HTTP calls, put timeouts and retries on the `HttpClient` with `Microsoft.Extensions.Http.Resilience` and keep the loop around `SendAsync` for cases that need the whole pipeline again.

## Cancellation

Both `SendAsync` and `TrySendAsync` throw `OperationCanceledException` when the caller's token is cancelled, so a caller that cancels is not told that the request "failed".

## Failure behaviour

| Situation | Result |
|---|---|
| A handler throws `DispatchFailedException` | Expected failure; same on both paths |
| A handler throws anything else | Thrown by `SendAsync`; `FailureKind.Error` from `TrySendAsync`; logged |
| A finally hook throws | Logged; the original outcome stands |
| An event handler throws | See [events](/guide/handlers/events#failure-behaviour) |
| The caller cancels | `OperationCanceledException` |

Local handlers run without a unit of work, so nothing is rolled back: a handler that wrote data before it threw keeps what it wrote.

## Limits and non-goals

- No `o.Errors` policy API, `Backoff` type, `[Retry]`, `[Timeout]` or `[Expires]` attributes.
- No fault events. The circuit breaker is for consumers of the consumer host, not for local dispatch.
- No exception handlers or actions: see [middleware](/guide/handlers/middleware#limits-and-non-goals).
- For messages that arrive from a transport, retries, failure policies and quarantine with replay are built: [consumer lifecycle](/guide/messaging/consumer-lifecycle) and [quarantine](/guide/durability/quarantine).

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `DispatchFailedException` escapes a handler call | You used `SendAsync`, which throws expected failures | Use `TrySendAsync` to get a `DispatchResult` |
| A retry charged a card twice | The loop retried after a timeout and the gateway had processed the first call | Pass a stable idempotency key to the gateway |
| `OperationCanceledException` instead of a failure | Cancellation is never mapped to a result | Catch it where the caller cancels |

## Security considerations

`TrySendAsync` does not copy an unexpected exception's message into the problem, so internal detail does not reach the caller. Messages in a `DispatchProblem` do reach the caller: keep them free of secrets.

## Compare and choose

Use a `DispatchProblem` for outcomes the caller can act on. Throw for bugs and outages. Use consumer failure policies for transport messages.

## Related

- [Middleware](/guide/handlers/middleware)
- [Events](/guide/handlers/events)
- [Validation](/guide/handlers/validation)
- [Quarantine](/guide/durability/quarantine)
- [Sagas](/guide/sagas)
