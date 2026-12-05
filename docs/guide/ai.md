# AI agents and MCP tools

`Sinew.AI` lets AI agents call your routes as Model Context Protocol (MCP) tools, under the same access policy, caller identity and audit as any other entry point. It also adds behaviors for model calls made through `Microsoft.Extensions.AI` (rate limits, token budgets, caching), and uses stream queries for token-by-token answers. Use it when an assistant needs governed access to business operations, such as a support bot reading order status.

## Quick start

The support assistant may look up an order's status, but only for the customer it is helping.

```csharp
[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;

public sealed class OwnOrdersOnly(OrdersDb db) : IResourceAuthorizer<GetOrderStatus>
{
    public async ValueTask<AuthorizationOutcome> AuthorizeAsync(
        GetOrderStatus query, ICallerContext caller, CancellationToken ct)
    {
        var customer = caller.Kind == CallerKind.Agent ? caller.ActingFor : caller.UserId;
        var owns = await db.Orders.AnyAsync(o => o.Id == query.OrderId && o.CustomerId.ToString() == customer, ct);
        return owns ? AuthorizationOutcome.Allow : AuthorizationOutcome.NotFound($"Order {query.OrderId}");
    }
}
```

```csharp
builder.Services.AddAuthentication()
    .AddJwtBearer("mcp", o =>
    {
        o.Authority = "https://login.shop.example/";
        o.Audience  = "https://orders.shop.example/mcp";     // tokens must be issued for this service
    });

builder.Services.AddSinew(o => o.AI(ai => ai.Mcp(m =>
{
    m.Resource = new Uri("https://orders.shop.example/mcp");
    m.AuthenticationScheme = "mcp";
    m.AuthorizationServers.Add(new Uri("https://login.shop.example/"));
})));

var app = builder.Build();
app.MapMcpTools(tools => tools.Add<GetOrderStatus>(
    "get_order_status", "Look up the status of one of the signed-in customer's orders"));
```

`MapMcpTools` serves the MCP Streamable HTTP endpoint at `/mcp` (change it with `m.Path`). The tool's input schema is generated at build time from `GetOrderStatus`, and its output schema from `OrderStatusDto`.

::: info
Without `CallerKinds.Agent` in `[Access]`, `tools.Add<GetOrderStatus>` fails the build. Adding `Agent` to a route is an access widening, so the [manifest diff](/guide/security/manifest) shows it to a security reviewer.
:::

## How it works

1. The MCP client (the agent runtime) calls `tools/call` with a bearer token.
2. ASP.NET Core authentication validates the token, including its audience.
3. The MCP entry adapter builds a `CallerContext` of kind `Agent`: the agent's identity in `ServiceId`, the user it acts for in `ActingFor`, the tenant from the token.
4. The arguments are bound to `GetOrderStatus` with the generated JSON context and dispatched through the normal pipeline: admission, access guard (the caller kind must be in `Callers`, then the policy runs against the agent's claims), rate limit, validation, resource authorizer, behaviors, handler.
5. The result is returned as structured tool content, or as a tool error if the dispatch failed. An audit record is written either way.

The agent never runs with the user's full privileges. It runs as itself, constrained by the route's policy, and `ActingFor` lets the resource authorizer scope it to one customer's data.

## Tool registration

```csharp
app.MapMcpTools(tools =>
{
    tools.Add<GetOrderStatus>("get_order_status", "Look up the status of one of the signed-in customer's orders");
    tools.Add<GetRecommendations>("get_recommendations", "Suggest products for the signed-in customer");
    tools.Add<CancelOrder>("cancel_order", "Cancel an order that has not shipped yet");
});
```

| Message kind | Allowed as a tool | MCP annotations set |
|---|---|---|
| `IQuery<T>` | Yes | `readOnlyHint: true` |
| `ICommand`, `ICommand<T>` | Yes | `readOnlyHint: false`; `idempotentHint: true` when `[Idempotent]` |
| `IStreamQuery<T>` | No (build error); use `MapStream` over HTTP | — |
| `IEvent`, `IIntegrationEvent` | No | — |

Tool names must be unique per host and match `^[a-z][a-z0-9_]{0,63}$`. XML doc comments on message properties become parameter descriptions in the input schema. Write descriptions for the model: say what the tool does and its limits ("only the signed-in customer's orders").

For `[Idempotent]` commands, the adapter uses the MCP request ID combined with the session as the idempotency key, so an agent runtime that retries a call does not cancel an order twice.

## MCP authorization

Tool calls follow the MCP authorization specification (revision 2026-07-28), which builds on OAuth 2.1:

| Rule | What Sinew does |
|---|---|
| The token is issued for this service | The client requests it with a resource indicator (RFC 8707) equal to `m.Resource`. The service validates the audience and rejects tokens issued for anything else |
| The client can discover how to get a token | The endpoint publishes OAuth protected resource metadata listing `m.AuthorizationServers`, and returns `401` with a `WWW-Authenticate` header pointing to it |
| The token is scoped to the user the agent serves | The adapter maps `sub` to `ActingFor` and the client (`azp` or `client_id`) to `ServiceId`. A token without a user produces an agent caller with `ActingFor = null`; routes that need a user deny it |
| No token passthrough | The incoming token is never forwarded. It is not available to handlers through `ICallerContext`, only its validated claims |
| Downstream calls use their own token | Use token exchange (RFC 8693) or Microsoft Entra on-behalf-of to get a token for the downstream audience |

A handler that calls the Shipping API for tracking details uses a separately exchanged token:

```csharp
builder.Services.AddHttpClient<ShippingTrackingClient>(c => c.BaseAddress = new Uri("https://shipping.shop.example/"))
    .AddTokenExchange(audience: "https://shipping.shop.example/");   // RFC 8693, subject = the incoming caller
```

On Microsoft Entra ID, use Microsoft.Identity.Web's downstream API support (on-behalf-of flow) instead; the rule is the same: one audience per token.

## Failure behaviour

Dispatch failures become MCP tool errors (`isError: true`) with a short, model-readable message. Details such as policy names or stack traces are never returned.

| Failure | Tool error code | Message to the agent |
|---|---|---|
| Token missing or wrong audience | HTTP 401 (before MCP) | — |
| `FailureKind.Denied` | `access_denied` | "You are not allowed to perform this action." |
| `FailureKind.NotFound` | `not_found` | The `NotFound` detail |
| `FailureKind.Invalid` | `invalid_arguments` | Validation errors per parameter, so the model can correct the call |
| `FailureKind.Shed` or rate limited | `busy` | "Try again in N seconds." |
| `FailureKind.Conflict` | `conflict` | The conflict detail |
| `FailureKind.Error` | `internal_error` | "The operation failed." plus the trace ID |

## Streaming answers

The storefront chat streams the assistant's answer token by token. Model the request as a stream query and bind it over Server-Sent Events:

```csharp
[Access(Policy = "Assistant.Ask", Callers = CallerKinds.User)]
[TokenBudget("assistant")]
[RateLimit("per-user", PermitsPerSecond = 1)]
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;

public sealed class AskShoppingAssistantHandler(IChatClient chat)
    : IStreamQueryHandler<AskShoppingAssistant, string>
{
    public async IAsyncEnumerable<string> HandleAsync(
        AskShoppingAssistant query, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var update in chat.GetStreamingResponseAsync(query.Question, cancellationToken: ct))
            yield return update.Text;
    }
}

app.MapStream<AskShoppingAssistant>("/assistant", method: "POST");
```

A shopper closing the tab cancels `ct`, which stops the model call and the token spend. See [HTTP streaming](/guide/http#streaming-with-server-sent-events) for error events mid-stream.

## Microsoft.Extensions.AI behaviors

Model calls go through an `IChatClient` pipeline. `Sinew.AI` adds middleware that understands the current `ICallerContext`, next to the middleware that `Microsoft.Extensions.AI` already provides:

```csharp
builder.Services.AddChatClient(sp => CreateProviderClient(sp))   // Azure OpenAI, OpenAI, Ollama, ...
    .UseModelRateLimit()          // Sinew.AI: honour provider 429 Retry-After within the caller's deadline
    .UseTokenBudget()             // Sinew.AI: record usage against the active budget
    .UseDistributedCache()        // Microsoft.Extensions.AI: cache identical requests
    .UseOpenTelemetry();          // Microsoft.Extensions.AI: GenAI semantic-convention spans and token metrics

builder.Services.AddSinew(o => o.AI(ai =>
{
    ai.Budget("assistant", perUser: 50_000, perTenant: 5_000_000, window: TimeSpan.FromDays(1));
}));
```

| Behavior | What it does | When the limit is hit |
|---|---|---|
| Model rate limits (`UseModelRateLimit`) | When the provider returns 429 with `Retry-After`, waits and retries if the wait fits in the caller's remaining deadline, at most `MaxWait` (default 10 s) | Fails as `FailureKind.Shed`, so the caller gets 503 with `Retry-After` instead of a hung request |
| Token budgets (`[TokenBudget]` + `UseTokenBudget`) | Checks the remaining budget before the handler runs; records actual input and output tokens from the provider's usage data; stops the stream when a single request exceeds `MaxTokensPerRequest` (default 4,000) | Before start: 429 ProblemDetails. Mid-stream: the stream ends with an `error` event |
| Response caching (`UseDistributedCache`) | Caches complete responses keyed by the prompt and options | — |
| Priority lanes | `[Admission(Priority.BestEffort)]` on background work such as product-description generation, so GPU-bound calls are shed before shopper-facing ones | 503 with `Retry-After` |

::: warning
Do not cache responses that depend on who is asking (order history, personal recommendations) with a shared cache key. Either leave those requests uncached or include the tenant and user in the prompt context so the keys differ.
:::

Budgets are counted per instance and reconciled through the store every 10 seconds, so a burst can overshoot a budget by up to one reconciliation interval. Treat them as cost controls, not billing records.

## Audit

Every tool call writes an audit record through `IAuditSink` (by default a structured log on the `Sinew.Audit` category plus the `sinew.mcp.tool.calls` metric):

| Field | Example |
|---|---|
| Agent (`ServiceId`) | `support-assistant` |
| Acting for | `user:3f1c...` |
| Tenant | `seller-42` |
| Tool and route | `get_order_status` → `Shop.Orders.GetOrderStatus` |
| Outcome | `Allowed`, `Denied`, `NotFound`, `Invalid`, `Error` |
| Arguments | Recorded with `[PersonalData]` properties redacted |
| Trace ID | Links to the distributed trace |

Route records to your SIEM by implementing `IAuditSink`. Audit writes are asynchronous and bounded; if the sink falls behind, records are dropped with a counter rather than blocking tool calls.

## Long jobs and documents

- An agent action that starts long work (re-indexing a catalogue, generating 10,000 product descriptions) should be a command that enqueues durable messages, not a long tool call. Return a job ID and expose a status query as a second tool.
- Multi-step agent jobs with waits or human approval belong in a workflow engine ([workflows](/guide/workflows)).
- Large documents passed between services go through [claim check](/guide/durability/claim-check).

## Testing

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(aliceId));

// Allowed: the agent acts for Alice
var status = await host.SendAsync(new GetOrderStatus(receipt.OrderId),
                                  caller: TestCaller.Agent(supportBotId, actingFor: aliceId));

// Denied as not found: the agent acts for Bob
var ex = await Assert.ThrowsAsync<DispatchException>(() =>
    host.SendAsync(new GetOrderStatus(receipt.OrderId),
                   caller: TestCaller.Agent(supportBotId, actingFor: bobId)).AsTask());
Assert.Equal(FailureKind.NotFound, ex.Failure);
```

To test the MCP binding end to end, host the app with `WebApplicationFactory<Program>` and call it with the MCP C# SDK client, issuing test tokens with the right audience from a local signing key.

## Related

- [Access policy and caller identity](/guide/security/access)
- [Manifest and CI gate](/guide/security/manifest)
- [Streaming queries](/guide/handlers/streaming)
- [HTTP endpoints](/guide/http)
- [Admission and load shedding](/guide/hyperscale/admission)
- [Threat model](/design/security)
