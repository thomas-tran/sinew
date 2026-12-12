---
title: HTTP adapter design
description: "The designed parts of the ASP.NET Core adapter that are not built: streaming, other success statuses, header binding, rate limiting, SignalR and build-time checks."
type: design
area: http
verified: 3a2d6c4
---

# HTTP adapter design

::: warning Design target, not built
Nothing on this page exists in `Sinew.AspNetCore` or in any `PublicAPI.*.txt` file. The built behaviour is in the guide [HTTP endpoints](/guide/http); where this page and the guide disagree, the guide and the code are right. This text was moved here from the guide so the design is kept. Names, defaults and statuses below are intent and may change. The built package has `MapCommand`, `MapQuery`, `WithIdempotency`, `AddSinewAspNetCore`, `AddSinewEntraAppOnly` and `MapSinewQuarantine`.
:::

## Streaming with Server-Sent Events

Design: `MapStream<TStream>(pattern)` for an `IStreamQuery<TItem>`, answering `GET` with 200 and `text/event-stream`. It writes each item of the `IAsyncEnumerable<TItem>` as one Server-Sent Event, using ASP.NET Core's `TypedResults.ServerSentEvents`.

- Strings are written as-is in the `data:` field; other item types as JSON.
- Pipeline failures that happen before the first item (denied, invalid, shed) are normal ProblemDetails responses with the status codes of the guide.
- A failure after the first item cannot change the status code. The binding sends a final `event: error` whose data is the ProblemDetails JSON, then closes the stream; the HTTP status stays 200.
- Client disconnect cancels the `CancellationToken` passed to the handler.
- Stream behaviors such as a token budget apply; see [streaming](/guide/handlers/streaming).

## Choosing the success status

Design: a command with a local handler has finished when the response is sent, so the default is 200 with the result, or 204 for a command with no result (this part is built). Two further defaults and two builder methods are not built:

| Message | Builder | Status |
|---|---|---|
| Remote command (no local handler), only staged in the outbox | default | 202, empty body |
| any command | `.Created(location)` | 201 with `Location` |
| any command | `.Accepted()` | 202 (body is the result, if any) |

Built today, a remote command is not distinguished from a local one, and the only success statuses are 200 and 204.

## Binding from headers

Design: a `[FromHeader]` attribute on a message property binds it from a request header. Allowlisted propagated headers would not be bound to messages. Not built: no header is bound to a message property.

## Rate limiting

Design: a rate-limit stage in the pipeline, with `RequireRateLimiting` on the returned builder, answering 429 with `Retry-After` set from the limiter, and `FailureKind.Shed` mapped to 503 with `Retry-After`. Overload shedding would drop `Critical` routes last. Built today there is no rate-limit stage, no 429 from the adapter and no `Retry-After` on a shed failure (`DispatchProblem.Status` maps `Shed` to 429, the adapter answers 503 or 504). See [admission control design](/design/admission-control).

## Failure mapping extensions

Design: a handler reports a domain failure by throwing `DispatchException`, and an `IExceptionHandler` can turn other exceptions into a fallback result before they become a 500. Not built under those names: the built exception is `DispatchFailedException`, and there is no exception-handler hook. Also designed: an unknown or suspended tenant answered with 404 by a tenant resolver, and a `Retry-After` for every 503.

## Build-time checks

Design: the analyzer [SNW0101](/reference/analyzers) fails the build when a message bound to HTTP has no `[Access]`, and a route parameter without a matching property or a message type bound twice to conflicting patterns fails the build. Built today these are checked while the endpoints are mapped, at host startup, and the analyzer does not exist. SNW0403, which would flag writes through the unit of work in an after-commit hook, does not exist either.

## Pushing updates with SignalR

Design: to tell a shopper's browser that an order went through, push from an after-commit hook. It would run only after the transaction and outbox hand-off committed, so the browser never sees an order that later rolled back. For status changes that happen later (confirmed, shipped), the web host would handle the integration event and push from that handler. After-commit failures would be logged and never roll back. Not built: there are no after-commit hooks and no SignalR helpers.

## Testing against the real host

Design: test the HTTP mapping with `WebApplicationFactory<Program>`, replacing the store and transports with in-memory ones through `AddSinew` overrides. Not built: `AddSinew` has no override mechanism for stores or transports. The built tests start a `WebApplication` on `Microsoft.AspNetCore.TestHost`.

## Anonymous callers and replaceable caller mapping

Design: anonymous `User` callers for public routes, a replaceable rule that decides whether a token is a `User` or a `Service`, a tenant set on the caller and a propagated deadline header that the adapter reads. Not built: the rule is fixed (see [HTTP endpoints](/guide/http#limits-and-security-considerations)), the tenant is not set and the header is not read.

## OpenAPI

Design: operations for the mapped routes, with request body and parameter metadata, an operation ID, an `Idempotency-Key` header parameter and an `x-sinew` extension. Not built; mapped routes do not appear in an OpenAPI document ([guide](/guide/http#openapi)).
