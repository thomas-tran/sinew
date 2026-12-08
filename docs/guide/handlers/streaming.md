---
title: Streaming
description: "Stream queries return IAsyncEnumerable items through the dispatcher, with stream behaviors and the stages that apply."
type: concept
area: dispatch
verified: af13b92
---

# Streaming

A stream query returns its result as a sequence of items that arrive over time, as an `IAsyncEnumerable<TItem>`. Use it when the caller benefits from seeing the first items before the last one exists: an AI answer token by token, a large export row by row, or a live feed of stock levels during a flash sale. Streams run in-process.

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Features that are not built are listed under [Limits and non-goals](#limits-and-non-goals).

::: info Status
Built and tested on net10.0 and net11.0, in-process through `IDispatcher.StreamAsync`. Not built: `MapStream` (Server-Sent Events over HTTP) in `Sinew.AspNetCore`, stream attributes. See [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md).
:::

## Quick start

<<< @/../samples/DocSamples/Streaming.cs#quick-start{csharp}

The caller enumerates with `await foreach`:

<<< @/../samples/DocSamples/Streaming.cs#quick-start-caller{csharp}

<<< @/../tests/DocSamples.Tests/StreamingTests.cs#test-quick-start{csharp}

## How it works

`dispatcher.StreamAsync` returns an `IAsyncEnumerable<TItem>` immediately. Nothing runs until the caller starts enumerating. On the first `MoveNextAsync`:

1. The fixed pipeline stages run once: telemetry, admission, access, validation and resource authorization, then the before hooks.
2. Stream behaviors wrap the handler's sequence, outermost first.
3. The handler's iterator starts and produces items one at a time.

Each item flows back through the stream behaviors to the caller. The stream ends when the handler's iterator completes, the caller stops enumerating, or the token is cancelled.

<<< @/../tests/DocSamples.Tests/StreamingTests.cs#test-lazy{csharp}

A stream query needs exactly one handler (SNW0001 and SNW0002). Streams are not transactional; there is no transaction in Sinew yet, and a stream that runs for minutes should not hold one open when there is.

## Writing stream handlers

### Mark the token with `[EnumeratorCancellation]`

`IAsyncEnumerable<T>` gets its cancellation token from two places: the argument to the handler and the token passed to `WithCancellation` by the consumer. `[EnumeratorCancellation]` makes the compiler combine them. Without it, a caller that cancels through `WithCancellation` does not stop your handler.

### Page through a store

<<< @/../samples/DocSamples/Streaming.cs#export{csharp}

Reading one page per call releases the connection between pages, so a slow consumer does not hold a connection for the whole export.

### Live feeds

A handler can stream until cancelled. This one streams stock levels for a flash-sale SKU from a bounded channel. Only the latest level matters, so the channel drops the oldest when the reader is slow:

<<< @/../samples/DocSamples/Streaming.cs#live-feed{csharp}

<<< @/../tests/DocSamples.Tests/StreamingTests.cs#test-live-feed{csharp}

## Which stages apply to streams

<<< @/../samples/DocSamples/Streaming.cs#hooks{csharp}

| Middleware | Applies to stream queries |
|---|---|
| Validation, `IResourceAuthorizer<T>` | Yes, once before the first item. A failure throws `DispatchFailedException` from the first `MoveNextAsync` |
| `IBeforeHandler<T>` | Yes, once before the first item; `NotFound`, `Invalid` and `Forbidden` end the stream before it starts |
| `IAfterHandler<,>` | No: a stream has no single result, so the generator attaches none |
| `IFinallyHandler<T>` | Yes, when the stream completes, fails or is abandoned |

<<< @/../tests/DocSamples.Tests/StreamingTests.cs#test-before-hook{csharp}

## Stream behaviors

`IStreamBehavior<TQuery, TItem>` wraps a stream the way `IBehavior<,>` wraps a request. It receives the query and a `next` function that returns the inner sequence, and returns its own sequence. It can filter, transform, count or stop items. It must be an open generic with exactly two type parameters.

<<< @/../samples/DocSamples/Streaming.cs#stream-behavior{csharp}

Stream behaviors are applied with `[Use(typeof(...))]` on the query or with `[assembly: ApplyBehavior(...)]`, and are ordered by `Order`, the same as other behaviors. See [middleware](/guide/handlers/middleware).

## Cancellation and back pressure

**Cancellation.** The token passed to the handler is cancelled when the caller's token is cancelled. When the caller breaks out of `await foreach`, the compiler disposes the enumerator, which runs your iterator's `finally` blocks and `await using` disposals. Put cleanup there, not after the loop.

**Back pressure.** `IAsyncEnumerable<T>` is pull-based: the handler's iterator advances only when the caller asks for the next item. Sinew adds no buffer between the handler and the caller.

Two places can still buffer:

- A source you read from (a model client, a channel) may buffer internally. Bound it.
- A behavior that collects items holds them all in memory. Cap the count or size.

## Example: AI answer streaming with a budget

The storefront assistant streams an answer and caps its length with a stream behavior. The behavior is applied with `[Use]` and constrained to queries that implement `IBudgetedPrompt`. The model is behind a small interface so the sample needs no model package; in production it would wrap an `IChatClient` from Microsoft.Extensions.AI.

<<< @/../samples/DocSamples/Streaming.cs#assistant{csharp}

<<< @/../tests/DocSamples.Tests/StreamingTests.cs#test-assistant{csharp}

Points to notice:

- The budget here counts items. A real budget would count model tokens.
- `yield break` in the behavior disposes the handler's enumerator, which ends the handler and the model call. The model stops generating.
- `[Access]` is checked once, before the first item. A caller kind that is not allowed gets `caller-kind-not-allowed`, and a policy with no evaluator registered fails closed with `no-policy-evaluator`.

## Limits

- Stream queries are in-process only.
- Streams are not transactional.
- A stream throws `DispatchFailedException` for expected failures at the first `MoveNextAsync`. A failure after the first item is an ordinary exception from the enumerator.
- Exceptions thrown inside a stream are not mapped to results; there is no `TrySendAsync` for streams.

## Limits and non-goals

- No HTTP binding for streams. `Sinew.AspNetCore` has `MapCommand` and `MapQuery` only. To serve a stream over Server-Sent Events, write a minimal API endpoint that calls `StreamAsync` and returns `TypedResults.ServerSentEvents`.
- `[Admission]`, `[RateLimit]` and `[Timeout]` attributes on a stream query do not exist.
- No global behavior registration (`o.Behaviors.Add`); use `[Use]` or `[assembly: ApplyBehavior]`.
- No exception handlers or actions for streams, and no idle or maximum-duration cutoffs.

## Security considerations

A stream runs the same admission, access and validation stages as a command, once, before the first item. Access is not re-checked per item. Do not hold a stream open on behalf of a caller whose access may be revoked mid-stream without checking in the handler.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Cancelling with `WithCancellation` does not stop the handler | The handler's token lacks `[EnumeratorCancellation]` | Add the attribute |
| `error SNW0001` for a stream query | No `IStreamQueryHandler<,>` | Add one |
| Nothing runs after `StreamAsync` | The stream is lazy | Enumerate it with `await foreach` |

## Compare and choose

Use a stream query for results that arrive over time. Use a normal query for a bounded result. Use an integration event for work that must survive a restart.

## Related

- [Handlers](/guide/handlers/)
- [Middleware](/guide/handlers/middleware)
- [HTTP bindings](/guide/http)
- [AI](/guide/ai)
- [Admission](/guide/hyperscale/admission)
