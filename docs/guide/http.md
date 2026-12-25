---
title: "HTTP endpoints"
description: "Mapping commands and queries to ASP.NET Core endpoints with Sinew.AspNetCore: binding, status codes, ProblemDetails and idempotency keys."
type: guide
area: http
verified: 3a2d6c4
---

# HTTP endpoints

::: info Status
Built. Tested on .NET 10 and .NET 11: `MapCommand`, `MapQuery`, the caller taken from the authenticated `HttpContext.User`, `UseSinewCaller()` for controllers and hand-written handlers, the access check through `AddSinewAspNetCore()`, route, query and JSON body binding, the status table and ProblemDetails, `WithIdempotency()`, the deadline from the endpoint's request timeout, the Entra app-only caller check and the OpenAPI description of the mapped routes. Verified against: an in-memory ASP.NET Core test server (`tests/Sinew.AspNetCore.Tests`). `UseSinewCaller()` was also run once by hand with a Razor Page and a SignalR hub (2026-12-23). Not verified: a real identity provider, a reverse proxy or gateway. Not built: `MapStream` and Server-Sent Events, `.Created(...)` and `.Accepted()`, 202 for a remote command, `[FromHeader]` binding, rate limiting and 429, a compile-time check that a bound route has `[Access]`, anonymous callers, SignalR helpers and after-commit hooks. The design for these is in [HTTP adapter design](/design/http-adapter).
:::

`Sinew.AspNetCore` exposes commands and queries as ASP.NET Core minimal API endpoints. `MapCommand` and `MapQuery` bind a message to an HTTP path, set the caller from the authenticated user, dispatch the message through the normal pipeline and write the result or a ProblemDetails response. Use them when a route has to be reachable from a browser, a mobile app, an API gateway or another service over HTTP.

The bindings are thin. They do not replace minimal APIs or MVC: you can mix them in one host, and the `RouteHandlerBuilder` they return takes the builder methods you already use, such as `RequireAuthorization`, `WithTags` and `WithRequestTimeout`.

## Quick start

<<< @/../samples/DocSamples/HttpPage.cs#messages{csharp}

<<< @/../samples/DocSamples/HttpPage.cs#services{csharp}

<<< @/../samples/DocSamples/HttpPage.cs#map-routes{csharp}

The handlers are the same handlers you call in-process with `IDispatcher`. There is no controller and no mapping code.

::: tip
A message needs `[Access]` before it can be mapped. `MapCommand` and `MapQuery` throw `InvalidOperationException` while the endpoints are mapped, so the host fails at startup, not on the first request, when:

- the message has no `[Access]` attribute (it is internal);
- `[Access]` allows neither `CallerKinds.User` nor `CallerKinds.Service`, because an HTTP request is always one of those;
- `[Access]` names a policy and no `IAccessPolicyEvaluator` is registered (call `AddSinewAspNetCore()`);
- a route parameter has no property of the same name on the message;
- Sinew or the generated module is not registered.

See [access policy](/guide/security/access). A compile-time check of the same rules is not built.
:::

## How it works

For each request the endpoint:

1. Reads the authenticated `HttpContext.User` and sets the `CallerContext` from it. A request with no verified identity has no caller, so the route denies it.
2. Binds the message from route values, the query string or the JSON body.
3. Calls `IDispatcher.TrySendAsync` and maps the `DispatchResult<T>` to a response. Expected failures do not throw.

The caller has kind `User` for a token with a subject, and `Service` for a token with `idtyp = app` or with no subject (identified by `client_id`, `azp`, `appid` or `sub`). See [caller kind](/guide/security/access#caller-kind). The deadline comes from the endpoint's ASP.NET Core request timeout, when one applies; see [deadlines](#deadlines). The pipeline order is fixed; see [middleware](/guide/handlers/middleware).

## Controllers and hand-written endpoints

An MVC controller, a Razor Page or a minimal API handler that you write yourself can inject `IDispatcher`. `UseSinewCaller()` gives it the caller that a mapped route would have for the same request. Without it, every dispatch from such an endpoint is denied with `no-caller-context`.

<<< @/../samples/DocSamples/HttpPage.cs#use-sinew-caller{csharp}

<<< @/../samples/DocSamples/HttpPage.cs#controller{csharp}

- **One set of rules.** The caller kind, the [Entra app-only](/guide/security/entra-app-only) check, the claims and the [deadline](#deadlines) come from the same code as for `MapCommand` and `MapQuery`.
- **An unauthenticated request has no caller.** Its dispatches are denied. It never becomes a `System` caller. Your endpoint decides the response: add `[Authorize]` or `RequireAuthorization()` to answer 401, because a denied `SendAsync` throws `DispatchFailedException`, which is a 500 when nothing handles it.
- **The caller is set just before the endpoint runs,** after authentication and authorization, wherever you call `UseSinewCaller()`. An endpoint that names its own authentication scheme gets the user of that scheme. If you call `UseRouting()` yourself, call `UseSinewCaller()` after it: before routing there is no endpoint to prepare, and dispatches are denied.
- **A caller that is already set is kept.** Mapped routes are left alone and set their own.
- **No caller for** middleware that dispatches, a request that matches no endpoint, and a SignalR hub method. A hub method runs in a dependency injection scope of its own, not in the scope of the HTTP request, and there is no adapter for it.

::: warning An internal route is one line away
`MapCommand` and `MapQuery` refuse to expose a message without `[Access]`. Your own endpoint has no such check: an internal route accepts any caller, so a controller that dispatches one exposes it to every authenticated user. Give every message that a controller sends an `[Access]`.
:::

With the Entra app-only option on, an app-only token that is not on the allowlist is logged and counted at every endpoint the middleware covers, also at one that never dispatches.

## Mapping methods

| Method | Message types | HTTP method | Success response |
|---|---|---|---|
| `MapCommand<TCommand>(pattern, method)` | `ICommand` | `POST` by default | 204 No Content |
| `MapCommand<TCommand, TResult>(pattern, method)` | `ICommand<TResult>` | `POST` by default | 200 OK with the result as JSON |
| `MapQuery<TQuery, TResult>(pattern)` | `IQuery<TResult>` | `GET` | 200 OK with the result as JSON |

The result type is a type argument: without it the call cannot infer the result from the command's interface. `method` accepts `POST`, `PUT`, `PATCH`, `DELETE` or `GET`; any other value throws `ArgumentException`. All three return a `RouteHandlerBuilder`, so they work on route groups:

<<< @/../samples/DocSamples/HttpPage.cs#route-group{csharp}

::: warning Keep GET for reads
`MapCommand` accepts `GET`, but a command changes state, and a `GET` is the one request another site can make for the user: a link the user follows is a top-level navigation, and a cookie with the ASP.NET Core default `SameSite=Lax` is sent with it. Sinew adds no anti-forgery check to any route, so a cookie-authenticated command on `GET` can be forged cross-site. Use `POST`, `PUT`, `PATCH` or `DELETE` for commands, and `MapQuery` for reads. For a route that a browser reaches with a cookie, also add ASP.NET Core's anti-forgery; a bearer token is not sent by the browser on its own.
:::

A command that finishes returns 200 with its result, or 204 without one, even when work continues afterwards through an outbox message. There is no builder for another success status. A before hook that returns `HookResult.Stop(result)` short-circuits with the same success status and the supplied result.

## Binding rules

Where each property of the message comes from depends on the HTTP method.

| Source | Applies to | Rule |
|---|---|---|
| Route values | All methods | A route parameter binds to the property with the same name, ignoring case (`{orderId}` binds `OrderId`). A parameter with no matching property throws when the endpoint is mapped |
| Query string | `GET`, `DELETE` | Properties the route did not bind and that are simple values bind from the query string: strings, numbers, `bool`, `Guid`, enums, date and time types, and arrays of those. `bool` is read in any case (`true`, `True`), and an enum is read from its number (`state=1`); an enum name needs a string enum converter. A complex property stays unbound. Several values for a property that holds one are a 400 |
| JSON body | `POST`, `PUT`, `PATCH` | The body is read as a JSON object and combined with the route values. A body that is not `application/json` is a 415, and one that is not a JSON object is a 400 |
| Headers | | Not bound to message properties. The `Idempotency-Key` header is read only by `WithIdempotency()` |
| Caller | All methods | Never bound from the request. Inject `ICallerContext` into the handler |

Binding assembles one JSON object and deserializes it with the message's `System.Text.Json` metadata, so the message and its result must be in the serializer's context (reflection-based serialization also works). Properties match by JSON name, ignoring case. The JSON depth limit is the serializer's `MaxDepth` (64 when it is not set). `required` members always are enforced; non-nullable constructor parameters are enforced only when the serializer option `RespectRequiredConstructorParameters` is on. Unknown JSON properties follow the serializer's setting, which ignores them by default. The request body size limit is ASP.NET Core's.

When a property is present in both the route and the body with different values, the request fails with 400 rather than picking one. A value that is not valid for a number or boolean property is a 400 with the property name.

## Status codes and ProblemDetails

Every failure is an RFC 9457 ProblemDetails response (`application/problem+json`), written through `IProblemDetailsService` so `AddProblemDetails(...)` customization applies. When the application did not call `AddProblemDetails()`, the endpoint still writes the problem.

| Outcome | Status | Notes |
|---|---|---|
| Success | 200, or 204 for a command with no result | |
| `FailureKind.Invalid`: validation errors, `HookResult.Invalid(...)`, a binding error, a missing, repeated or malformed `Idempotency-Key` | 400 | `HttpValidationProblemDetails` with an `errors` map. A missing key is an error only when the route was mapped with `requireKey: true` |
| Request has no verified caller | 401 | The authentication handler's challenge decides the headers (for example `WWW-Authenticate`); a handler that redirects keeps its redirect |
| `FailureKind.Denied` for an authenticated caller | 403 | The detail never names the policy |
| `FailureKind.NotFound`, `HookResult.NotFound(...)`, `AuthorizationOutcome.NotFound` | 404 | A dispatch inside the handler that finds no route is also a 404. It names the message type in Development only |
| `FailureKind.Conflict`; an idempotency key reused with a different request; a duplicate still running past the wait | 409 | The still-running case sets `Retry-After: 1` |
| Body is not `application/json` | 415 | |
| Client disconnected | 499 | The handler's token is cancelled. Nobody reads the response; the code labels logs and metrics |
| `FailureKind.Shed` with code `deadline-expired` | 504 | The deadline passed before the handler ran |
| Any other `FailureKind.Shed` | 503 | No `Retry-After` header is set |
| `FailureKind.Error`, an unhandled exception in a handler | 500 | The detail is shown only when the host environment is Development |

`DispatchProblem.Status` is a hint for hosts without an HTTP mapping of their own and differs from this table (for example it maps `Shed` to 429). The HTTP binding uses its own table, shown above. See [error handling](/guide/handlers/error-handling).

Each problem has the standard members plus these extensions: `traceId` (the W3C trace ID of the current activity, else the request's trace identifier), `route` (the route ID from the manifest), `failure` (the `FailureKind` name) and, for most failures, `code` (a stable, machine-readable code). The members that ASP.NET Core fills in by default, such as `type` and `title`, are not set by Sinew. A validation failure looks like this (illustrative):

```text
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json

{
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": { "City": ["City is required."] },
  "route": "Shop.Orders.PlaceOrder",
  "failure": "Invalid",
  "code": "validation-failed",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

A handler reports a domain failure by throwing `DispatchFailedException` with a `DispatchProblem` of the matching kind. The endpoint maps it like any other failure:

<<< @/../samples/DocSamples/HttpPage.cs#domain-failure{csharp}

To change the shape of every problem, use ASP.NET Core's `CustomizeProblemDetails`:

<<< @/../samples/DocSamples/HttpPage.cs#customise-problem{csharp}

The `code` extension is the `Code` of the `DispatchProblem`, so a client can branch on `"cart-checked-out"` without parsing `detail`. It is written for `Invalid`, `NotFound`, `Conflict` and `Shed` failures. The binding itself uses `invalid` for a request it cannot bind, `idempotency-key-reused` and `idempotency-key-in-flight` for the two 409 cases of an `Idempotency-Key`, and the dispatcher uses `validation-failed`, `route-not-found`, `resource-not-found` and `deadline-expired`.

`code` is never written for a denial (401 or 403) or an error (500). A policy name or an internal cause could be in it, and the response must not tell a caller which rule applied. Pick codes for your own failures that are safe to show to the caller, and give a missing resource the same code and detail as one the caller may not see, so the response does not reveal that it exists.

## Deadlines

The caller's deadline is taken from the ASP.NET Core request timeout that applies to the endpoint. Dispatch refuses a request whose deadline has already passed with a 504, and handlers see the deadline on `ICallerContext`:

<<< @/../samples/DocSamples/HttpPage.cs#request-timeout{csharp}

The timer starts only when `UseRequestTimeouts()` is in the pipeline. A propagated deadline header from another service is not read. See [admission and deadlines](/guide/hyperscale/admission).

## Idempotency keys

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

A route mapped with `.WithIdempotency()` stores a receipt for each (tenant, caller, route, key) with a hash of the request. The key comes from the `Idempotency-Key` header: 1 to 255 printable ASCII characters without spaces, sent once. The route needs `AddSinewMessaging()`, whose store keeps the receipts; without it a request that carries a key fails with 500. The built behaviour, with its limits, is on [idempotency receipts](/guide/durability/idempotency-receipts). In short:

| Request | Response |
|---|---|
| First request with key K | Runs the handler. Only a success (200 with the JSON body, or 204) is stored; a failed request leaves the key free |
| Retry with K and the same request | The stored status, content type and body, with `Idempotent-Replayed: true`. The handler does not run |
| Retry with K while the first is still running | Waits for the first result, up to `ConcurrentWait` (10 s by default), then 409 with `Retry-After: 1` |
| K with a different request | 409 Conflict |
| No key | Runs normally with no receipt; 400 when the route was mapped with `requireKey: true` |

::: info A replay checks access, then answers from the receipt
A repeat with the same key and the same request gets the stored response, and validation, behaviors and the handler do not run again. The route's access steps run first, as for a dispatch: the caller, the caller kinds, the `[Access]` policy and any `IResourceAuthorizer`. A caller who lost access after the first request gets the denial, not the stored response. ASP.NET Core authorization on the endpoint (`RequireAuthorization`, or a fallback policy) runs too, before the endpoint.

The receipt is scoped to the route and the caller: another caller who sends the same key gets an execution of its own and cannot read the stored response. The window is the receipt lifetime, 24 hours by default (`IdempotencyOptions.DefaultWindow`); set it per route with `window:` or for all routes with `ConfigureIdempotency`:

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotency-options{csharp}
:::

There is no `[Idempotent]` attribute and no configuration section for it. See [end-to-end idempotency](/guide/durability/idempotency) for the other layers.

## OpenAPI

The mapped routes are in the document that `Microsoft.AspNetCore.OpenApi` generates. Add that package to the application and call `AddOpenApi()` and `MapOpenApi()`; Sinew does not reference it and needs no other setup. `samples/ShopApi` does this under Native AOT.

Each operation describes what the binding does with a request:

| Part | What is documented |
|---|---|
| Route parameters | Every parameter of the pattern, with the prefixes of its route groups, typed as the property it binds. A prefix parameter that the message has no property for is a string |
| Query parameters | On `GET` and `DELETE`, the properties the [binding rules](#binding-rules) read from the query string, with the default value of an optional constructor parameter. A parameter is required only when the binding refuses a request without it: a `required` member, or a constructor parameter with no default when `RespectRequiredConstructorParameters` is on. Complex and computed properties are left out |
| Request body | On `POST`, `PUT` and `PATCH`, the message as `application/json`, unless the route binds every property. It is required only when it has to carry a member that the binding requires |
| `Idempotency-Key` header | On a route with `.WithIdempotency()`, required with `requireKey: true` |
| Success | 200 with the result type, or 204 without content for a command with no result |
| Failures | `application/problem+json` for 400, 401, 403, 404, 409, 500, 503 and 504, and for 415 where a body is read. 499 is left out, because no client receives it |
| Operation ID | The route ID, for example `Shop.Orders.PlaceOrder`, which is also the `route` of a problem. It needs `AddSinewAspNetCore()`. When a message is mapped more than once, only the first mapping gets the ID; name the others with `WithName`, which always wins |

`WithTags`, `WithSummary`, `WithDescription`, `WithName` and `ExcludeFromDescription` work as on any minimal API endpoint.

::: warning What the document does not say
- **The body schema is the whole message.** It includes a property that the route also binds. A client may leave that property out, or must send the same value as in the route. The document generator also lists every constructor parameter without a default as required in the schema, which is stricter than the binding (see [binding rules](#binding-rules)). A body that follows the schema binds.
- **An optional route parameter** (`{id?}`) is shown as required, because OpenAPI has no optional path parameters. On `GET` and `DELETE` the binding reads it from the query string when it is missing from the path; the document does not show that.
- **A result that can be null** has the schema of the type without `null`. The C# annotation on the type argument does not exist at run time.
- **Not included:** a summary from the XML comments of the message, the `Idempotent-Replayed` and `Retry-After` response headers, and security requirements for `[Access]`.
- **The quarantine endpoints** of `MapSinewQuarantine` are not in the document.

With only a source-generated `JsonSerializerContext`, the document needs metadata for the message, the result and the problem types. `AddProblemDetails()` adds the last. Swashbuckle and NSwag were not tested.
:::

## Authorization integration

`[Access(Policy = "...")]` names a standard ASP.NET Core authorization policy. `AddSinewAspNetCore()` registers an `IAccessPolicyEvaluator` that evaluates it with `IAuthorizationService` on every dispatch, so the policy handlers, requirements and claims transformations you already have keep working. Decisions are not cached.

Endpoint-level `RequireAuthorization(...)` runs first if you add it, in the ASP.NET Core authorization middleware. The dispatcher enforces the route's access on every dispatch, so a route without `RequireAuthorization` is still protected. Ownership checks that need data belong in an `IResourceAuthorizer<TMessage>`; see [resource authorization](/guide/security/access#resource-authorization).

## Failure behaviour

- **A handler that throws** (for example because the database is down) answers 500 with no detail outside Development. The client retries, with the same `Idempotency-Key` on an idempotent route.
- **Deny path:** 401 or 403 with no handler code run.
- **Overload:** a `Shed` failure is 503, or 504 for an expired deadline. Neither sets `Retry-After`. Adaptive load shedding is not built.
- **Binding problems:** a route parameter without a matching property fails when the endpoints are mapped; a bad value in a request is a 400, also when a converter or a constructor of the message throws.

## Testing

Test the pipeline without HTTP using the test host, which applies the same access checks and validation (it does not apply HTTP idempotency receipts):

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-place-order{csharp}

For the HTTP mapping itself (status codes, headers, ProblemDetails), start a `WebApplication` on `Microsoft.AspNetCore.TestHost`, as the package's own tests do, and call it with an `HttpClient`. See [testing](/guide/testing).

## Limits and security considerations

- **Caller kind is decided by a fixed rule.** For a token that the Entra app-only policy does not handle, a token with a `sub` claim and no `idtyp=app` claim becomes a `User`. Anything else becomes a `Service`, identified by `client_id`, `azp`, `appid` or `sub`. So a service token from another identity provider that carries `sub` is treated as a user. If a route allows only services, or treats users differently, that token is treated as a user.
- **The rule cannot be replaced.** The mapping class is internal. A mapped route sets the caller itself from the validated token, and fails if the request already has a different one. If your provider issues service tokens with `sub`, add an `idtyp` claim with the value `app` to them (in an authentication handler or a claims transformation), or use [`AddSinewEntraAppOnly`](/guide/security/entra-app-only) for Entra app-only tokens.
- **Only an authenticated principal counts.** Headers, the body and route values never set the caller. A request with no usable token has no caller, and the route denies it with 401. Anonymous `User` callers for public routes are not built, and the tenant is not set.
- **No rate limit.** There is no 429 and no rate-limit stage in Sinew. Whether ASP.NET Core's rate limiting works on the mapped endpoints is not tested.

## Related

- [Access policy and caller identity](/guide/security/access)
- [Middleware: behaviors and hooks](/guide/handlers/middleware)
- [Validation](/guide/handlers/validation)
- [End-to-end idempotency](/guide/durability/idempotency)
- [Admission and deadlines](/guide/hyperscale/admission)
- [HTTP adapter design](/design/http-adapter)
