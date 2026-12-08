---
title: "HTTP endpoints"
description: "Mapping commands and queries to ASP.NET Core endpoints with Sinew.AspNetCore."
type: guide
area: http
verified: af13b92
---

# HTTP endpoints

`Sinew.AspNetCore` exposes routes as ASP.NET Core minimal API endpoints. `MapCommand`, `MapQuery` and `MapStream` bind a message to an HTTP path, run the full dispatch pipeline (admission, access, rate limit, validation, behaviors, unit of work) and translate every result and failure into a consistent HTTP response. Use them when a route has to be reachable from a browser, a mobile app, an API gateway or another service over HTTP.

The bindings are thin by design. They do not replace minimal APIs or MVC: you can mix them freely in one host, and every builder method you know (`RequireAuthorization`, `WithTags`, `RequireRateLimiting`, `CacheOutput`) still works.

::: warning Stage 1 status
Part of this page is built, in the `Sinew.AspNetCore` package, and the code differs from the examples below in the ways listed here. The rest of the page is the design target.

**Built and tested:** `MapCommand` and `MapQuery`; the caller from the authenticated `HttpContext.User` (`User` or `Service`); the access check, with `AddSinewAspNetCore()` supplying the `IAuthorizationService` policy evaluator; route, query and JSON body binding; the status table and ProblemDetails (without 429); `.WithIdempotency()` for the `Idempotency-Key` header ([receipts](/guide/durability/idempotency-receipts)); the deadline from the endpoint's request timeout; produces metadata for success and problem statuses.

**Differences from the examples:**

- Calls take the result type explicitly: `MapCommand<PlaceOrder, OrderReceipt>("/orders")`, `MapQuery<GetOrderStatus, OrderStatusDto>(...)`, and `MapCommand<CancelOrder>(...)` for a command with no result. Without the generator a call cannot infer the result from the command's interface; the single-type-argument form needs the generator.
- The extension methods are in the `Sinew.AspNetCore` namespace.
- Binding is done at run time from `System.Text.Json` metadata, not from generated code. The message and result types must be in the serializer's context (reflection-based serialization also works). Properties are matched by their JSON name, and the JSON depth limit is the serializer's `MaxDepth` (64 by default, not 32). Non-nullable constructor parameters are enforced only when the serializer option `RespectRequiredConstructorParameters` is on; `required` members always are.
- A route without `[Access]`, one that only workloads may call, a policy with no evaluator, and a route parameter with no matching property throw while the endpoints are mapped, instead of failing the build ([SNW0101](/reference/analyzers) is not built).
- A request with no verified identity has no caller, so the route denies it with 401. Anonymous `User` callers, which the design allows for public routes, are not built.
- The `Service` rule is fixed: `idtyp = app`, or a token with no subject claim. It is not replaceable per host yet, but [`AddSinewEntraAppOnly`](/guide/security/entra-app-only) adds an allowlist rule for Entra app-only tokens that have a subject and no `idtyp` claim. The tenant is not set, and the propagated deadline header is not read.
- A client that disconnects gets the status 499 (the handler's token is cancelled); it is not a `FailureKind`.
- A failure with kind `Shed` is 504 for an expired deadline and 503 otherwise, without `Retry-After`.

**Not built:** `MapStream`, `.Created(...)` and `.Accepted()`, the `[Idempotent]` attribute (use `.WithIdempotency()`), `Idempotency:*` configuration keys, `[FromHeader]` binding, rate limiting (429), 202 for a remote command, the OpenAPI operation IDs and `x-sinew` extension, the manifest entry, the decision cache, admin endpoints, and the SignalR helpers.
:::

## Quick start

```csharp
// Orders.Contracts
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Access(Policy = "Orders.ReadOwn")]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;

// Catalog.Contracts
[Access(Policy = "Catalog.Read", Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

// Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Orders.Place",   p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"))
    .AddPolicy("Orders.ReadOwn", p => p.RequireAuthenticatedUser())
    .AddPolicy("Catalog.Read",   p => p.RequireAssertion(_ => true));   // public: anonymous shoppers allowed
builder.Services.AddProblemDetails();
builder.Services.AddSinew();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapCommand<PlaceOrder>("/orders");                    // POST, 200 OK with the receipt
app.MapQuery<GetOrderStatus>("/orders/{orderId}/status"); // GET, 200 OK
app.MapQuery<GetProduct>("/products/{sku}");              // GET, 200 OK

app.Run();
```

The handlers are the same handlers you call in-process with `IDispatcher`. No controller, no mapping code.

::: tip
A route bound to HTTP without `[Access]` fails the build with [SNW0101](/reference/analyzers). Unbound routes stay internal, so adding `MapCommand` is the moment you decide who may call it. See [access policy](/guide/security/access).
:::

## How it works

Each `Map*` call is recognised by the source generator at build time. For every binding it emits:

- a request delegate that binds the message, calls `IDispatcher.TrySendAsync` (or `StreamAsync`) and maps the `DispatchResult<T>` to a response, with no reflection and no exceptions on the expected failure paths;
- endpoint metadata for OpenAPI (request body, parameters, response types, problem types, the `Idempotency-Key` header);
- an entry in the [manifest](/guide/security/manifest) recording the HTTP method, pattern and the route's access level.

At runtime the endpoint sets the `CallerContext` from the authenticated `HttpContext.User` before dispatch: kind `User` for user tokens, `Service` for client-credential tokens (see [caller identity](/guide/security/access#caller-context-per-entry-adapter)). The deadline comes from the endpoint's ASP.NET Core request timeout, when one is configured. The pipeline order is fixed; see [middleware](/guide/handlers/middleware).

## Mapping methods

| Method | Message types | Default HTTP method | Success response |
|---|---|---|---|
| `MapCommand<T>(pattern)` | `ICommand`, `ICommand<TResult>` | POST | 200 OK with the result; 204 for `ICommand`; 202 for a remote command |
| `MapQuery<T>(pattern)` | `IQuery<TResult>` | GET | 200 OK with the result |
| `MapStream<T>(pattern)` | `IStreamQuery<TItem>` | GET | 200 OK, `text/event-stream` |

All three return an ASP.NET Core `RouteHandlerBuilder`, so they work on route groups:

```csharp
var cart = app.MapGroup("/cart").WithTags("Cart").RequireRateLimiting("storefront");
cart.MapCommand<AddToCart>("/items");
cart.MapQuery<GetCart>("/");
```

`MapCommand` and `MapStream` accept an optional `method` argument for the cases where POST or GET is not the right verb:

```csharp
app.MapCommand<CancelOrder>("/orders/{orderId}", method: "DELETE");
app.MapStream<AskShoppingAssistant>("/assistant", method: "POST");   // long questions in a JSON body
```

### Choosing the success status

A command with a local handler has finished when the response is sent: its transaction committed, and the result describes what was stored. So the default is 200 with the result, or 204 for a command with no result. `PlaceOrder` returns 200 with the receipt even though the checkout saga carries on afterwards; the order itself exists. A remote command (one with no local handler) is only staged in the outbox, so it returns 202 Accepted.

Change it per endpoint when a different status describes the outcome better:

```csharp
app.MapCommand<PlaceOrder>("/orders")
   .Created(receipt => $"/orders/{receipt.OrderId}");   // 201 Created with a Location header

app.MapCommand<SubmitReturn>("/returns").Accepted();    // 202: the return is reviewed later
```

| Message | Builder | Status |
|---|---|---|
| `ICommand<TResult>` | default | 200 with the result |
| `ICommand` (no result) | default | 204, empty body |
| Remote command (no local handler) | default | 202, empty body |
| any command | `.Created(location)` | 201 with `Location` |
| any command | `.Accepted()` | 202 (body is the result, if any) |
| `IQuery<TResult>` | default | 200 |

A before hook that returns `HookResult.Stop(result)` short-circuits with the same success status and the supplied result.

## Binding rules

The generator decides at build time where each property of the message comes from. The rules are fixed and listed in the OpenAPI document, so clients never guess.

| Source | Applies to | Rule |
|---|---|---|
| Route values | All methods | A route parameter binds to the property with the same name, case-insensitive (`{orderId}` → `OrderId`). A route parameter with no matching property is a build error |
| Query string | GET, DELETE | Remaining simple properties (string, numbers, `Guid`, enums, `DateTimeOffset`, and arrays of those) bind from the query string |
| JSON body | POST, PUT, PATCH | The body deserializes into the message using the generated System.Text.Json context. Route values are then applied |
| Headers | All methods | Only through `[FromHeader]` on a property. Allowlisted propagated headers are not bound to messages |
| Caller | All methods | Never bound from the request. Inject `ICallerContext` into the handler instead |

When a property is present in both the route and the body with different values, the request fails with 400 rather than picking one silently:

```csharp
// PUT /orders/7b1.../shipping-address  { "orderId": "9c2...", ... }  → 400, "orderId" mismatch
public sealed record ChangeShippingAddress(Guid OrderId, Address ShipTo) : ICommand;
app.MapCommand<ChangeShippingAddress>("/orders/{orderId}/shipping-address", method: "PUT");
```

Size and depth limits apply before deserialization (the defaults are ASP.NET Core's request body limit and a JSON depth of 32). Unknown JSON properties are ignored. Required properties (`required` members or non-nullable constructor parameters) that are missing produce a 400 validation problem, not a `null` in your handler.

## Status codes and ProblemDetails

Every failure is an RFC 9457 ProblemDetails response (`application/problem+json`). The binding uses `TrySendAsync`, so shed, denied and invalid requests do not throw.

| Outcome | Source | Status | Notes |
|---|---|---|---|
| Success | Handler | 200 / 201 / 202 / 204 | See above |
| `HookResult.Invalid(...)`, validator errors | Before hook, validation stage | 400 | `HttpValidationProblemDetails` with an `errors` map |
| Missing or malformed `Idempotency-Key` on a `.WithIdempotency()` route | The route | 400 | A missing key only when the route was mapped with `requireKey: true` (default `false`) |
| Not authenticated | Access guard | 401 | `WWW-Authenticate` set by the authentication handler |
| `HookResult.Forbidden(...)`, policy denied, `AuthorizationOutcome.Deny` | Access guard, hooks, resource authorizer | 403 | The detail never reveals the policy expression |
| `HookResult.NotFound(...)`, `AuthorizationOutcome.NotFound`, unknown or suspended tenant | Hooks, resource authorizer, tenant resolver | 404 | |
| `FailureKind.Conflict`, idempotency key reused with a different request, or a duplicate still in flight past the wait | Handler, the route | 409 | The in-flight case sets `Retry-After: 1` |
| Rate limit exceeded | Rate-limit stage | 429 | `Retry-After` set from the limiter |
| `FailureKind.Shed` (overload) | Admission | 503 | `Retry-After` set; see [admission](/guide/hyperscale/admission) |
| Deadline already expired | Admission | 504 | The request is dropped before the handler runs |
| `FailureKind.Error`, unhandled exception | Handler | 500 | Exception details only in Development |

Each problem carries the standard members plus three extensions: `traceId` (W3C trace ID), `route` (the route ID from the manifest) and `failure` (the `FailureKind` name). A handler reports a domain failure by throwing `DispatchException` with the matching kind, for example `throw new DispatchException(FailureKind.Conflict, "Cart already checked out")`; the binding maps it like any other failure. An `IExceptionHandler` can turn other exceptions into a fallback result before they become a 500.

```text
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json

{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "detail": "Shipped orders are returned, not cancelled",
  "route": "Shop.Orders.CancelOrder",
  "failure": "Invalid",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

To customise the shape, use ASP.NET Core's `AddProblemDetails(o => o.CustomizeProblemDetails = ...)`. Sinew writes through `IProblemDetailsService`, so the customisation applies.

## Idempotency keys

A route mapped with `.WithIdempotency()` stores a receipt for each (tenant, caller, route, key) with a hash of the request. The key comes from the `Idempotency-Key` request header. The built behaviour, with its limits and tests, is on [idempotency receipts](/guide/durability/idempotency-receipts); in short:

| Request | Response |
|---|---|
| First request with key K | Runs the handler. Only a success (200 with the JSON body, or 204) is stored |
| Retry with K and the same request | The stored status, content type and body, with `Idempotent-Replayed: true`. The handler does not run |
| Retry with K while the first is still running | Waits for the first result, up to `ConcurrentWait` (10 s by default), then 409 with `Retry-After: 1` |
| K with a different request | 409 Conflict |
| No key | Runs normally with no receipt; 400 when the route was mapped with `requireKey: true` |

A receipt belongs to one route and one caller, so another caller who sends the same key gets an execution of its own and cannot read the stored response. The access check runs inside the dispatch, which a replay does not enter: a caller who lost access since the first request can still replay a success inside the window. The window is 24 hours by default; override it per route with `window:` or for all routes with `ConfigureIdempotency`. There is no `[Idempotent]` attribute and no `Idempotency:*` configuration section. See [end-to-end idempotency](/guide/durability/idempotency) for the other six layers.

## OpenAPI

Endpoint metadata is generated at compile time, so it works with Native AOT and with `Microsoft.AspNetCore.OpenApi` on .NET 10 and .NET 11 without extra configuration:

```csharp
builder.Services.AddOpenApi();
app.MapOpenApi();
```

For each binding the document contains the operation ID (the message type name), the request schema from the generated JSON context, every response type from the status table above with the matching ProblemDetails schema, the `Idempotency-Key` header parameter on idempotent routes (not built), and an `x-sinew` extension with the route ID and access policy. XML doc comments on the message record become the operation summary and property descriptions.

## Authorization integration

`[Access(Policy = "...")]` names a standard ASP.NET Core authorization policy. The access guard evaluates it with `IAuthorizationService`, so policy handlers, requirements and claims transformations you already have keep working. Decisions are cached per caller and route for `Access:DecisionCacheTtl` (10 s).

Endpoint-level `RequireAuthorization(...)` still runs first if you add it, as ASP.NET Core middleware. It is optional: the dispatcher enforces the route's policy whether the call arrives over HTTP, a transport or MCP, so a route cannot be exposed by a binding that forgot the endpoint policy. Ownership checks that need data belong in an `IResourceAuthorizer<TMessage>`; see [resource authorization](/guide/security/access#resource-authorization).

## Streaming with Server-Sent Events

`MapStream` writes each item of an `IAsyncEnumerable<TItem>` as one Server-Sent Event, using ASP.NET Core's `TypedResults.ServerSentEvents`.

```csharp
app.MapStream<AskShoppingAssistant>("/assistant");   // GET /assistant?question=...
```

- Strings are written as-is in the `data:` field; other item types as JSON.
- Pipeline failures that happen before the first item (denied, invalid, shed) are normal ProblemDetails responses with the status codes above.
- A failure after the first item cannot change the status code. The binding sends a final `event: error` whose data is the ProblemDetails JSON, then closes the stream.
- Client disconnect cancels the `CancellationToken` passed to the handler.
- Stream behaviors such as a token budget apply; see [streaming](/guide/handlers/streaming) and [AI](/guide/ai).

## Pushing updates with SignalR

To tell the shopper's browser that the order went through, push from an after-commit hook. It runs only after the transaction and outbox hand-off committed, so the browser never sees an order that later rolled back.

```csharp
public sealed class PushOrderAccepted(IHubContext<OrderStatusHub> hub, ICallerContext caller)
    : IAfterCommit<PlaceOrder, OrderReceipt>
{
    public async ValueTask AfterCommitAsync(PlaceOrder cmd, OrderReceipt receipt, CancellationToken ct) =>
        await hub.Clients.User(caller.UserId!).SendAsync("orderAccepted", receipt.OrderId, ct);
}
```

For status changes that happen later (confirmed, shipped), handle the integration event in the web host and push from that handler:

```csharp
public sealed class PushOrderConfirmed(IHubContext<OrderStatusHub> hub) : IEventHandler<OrderConfirmed>
{
    public async ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct) =>
        await hub.Clients.Group($"order-{evt.OrderId}").SendAsync("orderConfirmed", evt.OrderId, ct);
}
```

After-commit failures are logged and never roll back. Do not write through the unit of work in an after-commit hook ([SNW0403](/reference/analyzers)).

## Failure behaviour

- **Database down:** the command fails with 500 before anything is staged; the client retries with the same `Idempotency-Key`.
- **Overload:** 503 with `Retry-After`. `Critical` routes are shed last.
- **Deny path:** 401/403 with no handler code run and no exception allocated.
- **Mid-stream errors:** the SSE stream ends with an `error` event; the HTTP status stays 200.
- **Binding mismatch:** a route parameter without a matching property, or a message type bound twice to conflicting patterns, fails the build.

## Testing

Test the pipeline without HTTP using the test host, which applies the same access checks and validation (it does not apply HTTP idempotency receipts):

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
Assert.Single(host.Published<OrderPlaced>(), e => e.OrderId == receipt.OrderId);
```

For the HTTP mapping itself (status codes, headers, ProblemDetails), use `WebApplicationFactory<Program>` and replace the store and transports with in-memory ones through `AddSinew` overrides. See [testing](/guide/testing).

## Limits and security considerations

- **Caller kind is decided by a fixed rule.** For a token that the Entra app-only policy does not handle, a token with a `sub` claim and no `idtyp=app` claim becomes a `User`. Anything else becomes a `Service`, identified by `client_id`, `azp`, `appid` or `sub`. So a service token from another identity provider that carries `sub` is treated as a user. If a route allows only services, or treats users differently, that token is treated as a user.
- **There is no public mapper.** The mapping class is internal, and the endpoint helper sets the caller itself from the validated token, replacing one set earlier. If your provider issues service tokens with `sub`, add an `idtyp` claim with the value `app` to them (in an authentication handler or a claims transformation). A public hook may be added in a later minor release.
- **Only an authenticated principal counts.** Headers, the body and route values never set the caller. A request with no usable token has no caller, and the route denies it.

## Related

- [Access policy and caller identity](/guide/security/access)
- [Middleware: behaviors and hooks](/guide/handlers/middleware)
- [Validation](/guide/handlers/validation)
- [End-to-end idempotency](/guide/durability/idempotency)
- [Admission and load shedding](/guide/hyperscale/admission)
- [Streaming queries](/guide/handlers/streaming)
