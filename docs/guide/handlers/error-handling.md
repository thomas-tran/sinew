# Error handling

Today Sinew separates failures into two groups and has no error policy engine. An **expected failure** is part of the contract (a declined card, a missing order, invalid input). It travels as a `DispatchFailedException` from `SendAsync` and as a value from `TrySendAsync`. An **unexpected failure** is a bug or an outage (the gateway is down). It is thrown as it is. The caller decides whether to retry. Retry policies, scheduled retries, quarantine, fault events and circuit breakers are designed but not built; see [Planned, not yet available](#planned-not-yet-available).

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

`DispatchProblem.Status` gives an HTTP-style status for each kind (400 for `Invalid`, 409 for `Conflict`). Use `TrySendAsync` when failure is common and `SendAsync` when it is exceptional. A caller can turn a result into a message for the shopper:

<<< @/../samples/DocSamples/ErrorHandling.cs#describe{csharp}

An unexpected failure is also logged by the dispatcher with the route ID, so the details stay out of the response and in the log.

## Finally hooks see the outcome

A finally hook runs on every dispatch and receives the exception that ended it, or `null`. A failure inside a finally hook is logged and does not replace the outcome. See [middleware](/guide/handlers/middleware#finally-hooks).

<<< @/../samples/DocSamples/ErrorHandling.cs#finally-hook{csharp}

## Retrying

There is no retry action and no scheduled retry. A retry is a loop around `SendAsync` in the caller. Each call is a new dispatch: the whole pipeline runs again, including validators, behaviors and hooks, and there is no shared attempt state.

<<< @/../samples/DocSamples/ErrorHandling.cs#retry{csharp}

<<< @/../tests/DocSamples.Tests/ErrorHandlingTests.cs#test-retry{csharp}

Retry only what is safe to repeat. There is no idempotency key or dedupe yet, so a retry after a timeout can authorize a payment twice if the gateway processed the first request. Do not retry an expected failure: a declined card will be declined again. Retries multiply: three retries inside a caller that is itself retried by its own caller is nine calls to the gateway. For outbound HTTP calls, put timeouts and retries on the `HttpClient` with `Microsoft.Extensions.Http.Resilience` and keep the loop around `SendAsync` for cases that need the whole pipeline again.

## Cancellation

Cancellation is never turned into a failure value. Both `SendAsync` and `TrySendAsync` throw `OperationCanceledException` when the caller's token is cancelled, so a caller that cancels is not told that the request "failed".

## Failure behaviour

| Situation | Result |
|---|---|
| A handler throws `DispatchFailedException` | Expected failure; same on both paths |
| A handler throws anything else | Thrown by `SendAsync`; `FailureKind.Error` from `TrySendAsync`; logged |
| A finally hook throws | Logged; the original outcome stands |
| An event handler throws | See [events](/guide/handlers/events#failure-behaviour) |
| The caller cancels | `OperationCanceledException` |

There is no transaction yet, so nothing is rolled back: a handler that wrote data before it threw keeps what it wrote.

## Planned, not yet available

::: warning Planned, not yet available
Nothing in this section exists in the code. It is the intended design, fenced as `text`. In particular, none of the `o.Errors` API, the `Backoff` type or the error attributes exists.
:::

**Error policies.** Policies per message and exception type, with actions such as `RetryInline`, `RetryWithCooldown`, `ThenSchedule`, `PauseListener`, `Quarantine`, `Discard`, `PublishFault` and `Custom<TAction>`:

```text
o.Errors.For<AuthorizePayment>()
    .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
    .On<GatewayThrottledException>().PauseListener(TimeSpan.FromSeconds(30))
    .On<ContractException>().Quarantine()
    .OnExhausted().PublishFault();
```

**Attributes.** `[Retry(n)]`, `[Timeout(Seconds = s)]` and `[Expires(Seconds = s)]` on messages and handlers.

**Message routes.** Default policies for consumers, attempt counts carried in the envelope, `IMessageContext.Attempt`, permanent-failure reasons such as `Invalid` and `Expired`, and quarantine with replay. These need the messaging package.

**Circuit breakers and poison policy.** `o.Errors.Listener("payments").CircuitBreaker(...)` and `OnPoison.ParkKey` or `SkipAndContinue` for ordered routes.

**Exception handlers and exception actions** run after a rollback and need the unit of work. See [middleware](/guide/handlers/middleware#planned-not-yet-available).

**Test host additions** such as `host.DeliverAsync(...)`, `host.Time.Advance(...)` and `host.Quarantined()` would arrive with the messaging package.

## Related

- [Middleware](/guide/handlers/middleware)
- [Events](/guide/handlers/events)
- [Validation](/guide/handlers/validation)
- [Quarantine](/guide/durability/quarantine)
- [Sagas](/guide/sagas)
