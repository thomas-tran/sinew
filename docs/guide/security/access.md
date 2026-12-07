# Access policy and caller identity

Every route in Sinew has an access level, and the dispatcher enforces it no matter how the call arrives: in-process, over HTTP, from a broker, from a background job or from an AI agent. Routes are internal until you expose them with `[Access]`, every entry adapter states who the caller is, and data-dependent checks such as "this customer owns this order" run in a resource authorizer. Read this page before you bind your first route.

## Quick start

```csharp
// Shoppers, back-office services and consuming workloads may place orders
[Access(Policy = "Orders.Place")]                               // Callers defaults to User | Service | Workload
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

// Shoppers and the support assistant may read status, but only for the shopper's own orders
[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;

public sealed class OwnOrdersOnly(OrdersDb db) : IResourceAuthorizer<GetOrderStatus>
{
    public async ValueTask<AuthorizationOutcome> AuthorizeAsync(
        GetOrderStatus query, ICallerContext caller, CancellationToken ct)
    {
        var owner = await db.Orders.Where(o => o.Id == query.OrderId)
                                   .Select(o => (Guid?)o.CustomerId)
                                   .SingleOrDefaultAsync(ct);

        var customer = caller.Kind == CallerKind.Agent ? caller.ActingFor : caller.UserId;
        return owner is { } id && id.ToString() == customer
            ? AuthorizationOutcome.Allow
            : AuthorizationOutcome.NotFound($"Order {query.OrderId}");   // do not reveal that it exists
    }
}

// Internal: no [Access], callable only from code in this process
public sealed record RecalculateCartTotals(Guid CartId) : ICommand;
```

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Orders.Place",   p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"))
    .AddPolicy("Orders.ReadOwn", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.read"));
```

The resource authorizer is discovered by the generator; there is nothing to register.

## How it works

The access guard is stage 3 of the [pipeline](/guide/handlers/middleware), after telemetry and admission and before validation and behaviors. For each dispatch it asks three questions, in order:

1. **Is this route reachable by this kind of caller?** Internal routes accept only in-process calls. Protected routes accept the caller kinds listed in `Callers`.
2. **Does the caller satisfy the policy?** The policy name is an ASP.NET Core authorization policy, evaluated with `IAuthorizationService` against the caller's verified claims. Decisions are cached per caller and route for `Access:DecisionCacheTtl`.
3. **Is this caller allowed to touch this resource?** Optional: the route's `IResourceAuthorizer<TMessage>` runs at stage 6, after validation, so it can trust the message shape.

Internal routes skip the authorization call entirely, which is why the in-process path stays in the nanosecond range. The [caller identity design](/design/caller-identity-and-access) has the full decision table.

## Default-internal routes

A message without `[Access]` is **internal**. Code running in the same process can send it through `IDispatcher`; nothing outside the process can reach it.

| Route | Reachable from | Build check |
|---|---|---|
| Internal (no `[Access]`) | In-process `IDispatcher` calls only | Binding it to HTTP or MCP fails the build ([SNW0101](/reference/analyzers)) |
| Protected (`[Access]`) | In-process plus every binding whose caller kind is in `Callers` | Recorded in the manifest; widening it fails CI unless approved |
| Consumed from a transport | The consumer host, as a `Workload` caller | See below |

Messages received from a transport are bound routes too. An integration event or remote command consumed from a broker without `[Access]` has an implicit access level of `Callers = CallerKinds.Workload` with no policy: any workload identity that the transport's own ACLs allow to produce on that destination. A message with `[Access]` and the default `Callers` also accepts `Workload`, and its policy is evaluated against the producing workload's identity. To accept only workloads, and only the right one, set both explicitly:

```csharp
[Message("payments.authorize-payment", Version = 1)]
[Access(Policy = "Payments.FromCheckout", Callers = CallerKinds.Workload)]
public sealed record AuthorizePayment(Guid OrderId, decimal Amount) : ICommand;
```

`Payments.FromCheckout` can then require the Orders service's workload identity claim. Both the implicit and explicit cases appear in the [manifest](/guide/security/manifest).

In a [modular monolith](/guide/hosting#modular-monolith), "in-process" means "in the same module": calling another module's internal route fails the build with SNW0501.

## `[Access]` options

| Property | Default | Meaning |
|---|---|---|
| `Policy` | none (required) | Name of an ASP.NET Core authorization policy. An empty string is a build error |
| `Callers` | `CallerKinds.User \| CallerKinds.Service \| CallerKinds.Workload` | Caller kinds that may reach the route through a binding. `Agent`, `Device` and `System` are always opt-in |

`CallerKinds` is a flags enum with one value per `CallerKind`: `User`, `Service`, `Workload`, `System`, `Agent`, `Device`. A route is an AI agent tool only if `Callers` includes `Agent`, and accepts background jobs only if it includes `System`. Keep the list as short as the use case allows: every value you add is an access widening that CI flags.

## Caller context per entry adapter

The entry adapter that receives the input sets the `CallerContext` before dispatch. Handlers read it by injecting `ICallerContext`; nothing uses `AsyncLocal`.

| Entry adapter | `Kind` | Identity fields | Tenant from | Deadline |
|---|---|---|---|---|
| ASP.NET Core binding | `User` (user token or anonymous) or `Service` (client-credentials token) | `UserId` or `ServiceId` from verified claims | `ITenantResolver` (claim, header, subdomain, route) | Endpoint request timeout |
| Consumer host | `Workload` | `ServiceId` = the consuming service's identity; the original user is kept in `Claims` for audit only | Envelope, checked against the workload's allowed tenants | None ([durable messages never inherit one](/design/caller-identity-and-access)) |
| Background job, recurring message | `System` | `CallerContext.System("job-name")` | Explicit, through `ForTenant` | None |
| MCP tool | `Agent` | Agent identity in `ServiceId`, the user in `ActingFor` | Token claim | MCP request timeout |
| IoT ingress | `Device` | Device identity verified by the IoT broker | Device registry | None |

Nested dispatch inherits the caller and the remaining deadline. A handler for `PlaceOrder` that sends `RecalculateCartTotals` does so as the same shopper.

The HTTP mapping from a token to `User` or `Service` is a fixed rule with a known limit for tokens from non-Entra providers: see [Limits and security considerations](/guide/http#limits-and-security-considerations).

A background job that dispatches without setting a caller is denied. Create one explicitly:

```csharp
public sealed class NightlyRepricing(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>()
             .Set(CallerContext.System("nightly-repricing"));

        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        await dispatcher.SendAsync(new RebuildBestSellers(), ct);
    }
}
```

Recurring messages declared with `o.Recurring<T>(...)` get a `System` caller named after the message automatically.

## Elevation with `AsSystem`

Sometimes a handler must do something the current caller may not: a shopper's `CancelOrder` must also void a payment that only the system may void. Elevate explicitly:

```csharp
public sealed class CancelOrderHandler(OrdersDb db, IDispatcher dispatcher) : ICommandHandler<CancelOrder>
{
    public async ValueTask HandleAsync(CancelOrder cmd, CancellationToken ct)
    {
        var order = await db.Orders.SingleAsync(o => o.Id == cmd.OrderId, ct);
        order.Cancel();
        await dispatcher.AsSystem("void payment on customer cancellation")
                        .SendAsync(new VoidPayment(order.Id), ct);
    }
}
```

- The target route must list `CallerKinds.System` in `Callers`; otherwise the call is denied.
- Every elevation writes an audit record with the original caller, the reason and the route.
- `ForTenant(tenantId)` follows the same rules: `System` callers only, always audited.

This is the guard against the confused-deputy problem: a handler can never silently use more privilege than its caller has.

## Resource authorization

Policies answer "may this kind of caller do this kind of thing". `IResourceAuthorizer<TMessage>` answers "may this caller do it to this record". It runs after validation and before behaviors.

| Outcome | Effect on HTTP | Effect on a message route |
|---|---|---|
| `AuthorizationOutcome.Allow` | Continue | Continue |
| `AuthorizationOutcome.Deny(reason)` | 403 | Quarantined with reason `AccessDenied`, not retried |
| `AuthorizationOutcome.NotFound(detail)` | 404 | Quarantined with reason `AccessDenied` |

Prefer `NotFound` when revealing that a record exists would leak information, as with another customer's order. For tenant isolation, the tenant check happens before your authorizer runs: a caller from tenant `seller-42` cannot reach data in `seller-7` even if your authorizer forgets to check. See [multi-tenancy](/guide/multi-tenancy).

## Deny behaviour

A denial is a normal result, not an exceptional one. It costs no exception on bindings and is always counted (`sinew.access.denied`) and logged with the route, caller kind and reason (never the policy expression).

| Called through | What the caller sees |
|---|---|
| `IDispatcher.SendAsync` | `DispatchException` with `Failure == FailureKind.Denied` |
| `IDispatcher.TrySendAsync` | `DispatchResult` with `IsSuccess == false`, `Failure == FailureKind.Denied` |
| HTTP binding | 401 when unauthenticated, otherwise 403 ProblemDetails |
| MCP tool | Tool error result `access_denied`; the agent is not told which policy failed |
| Consumer host | Quarantined with reason `AccessDenied`; never retried, because retrying cannot change the answer |

At high message rates, consumer decisions are cached per (workload identity, route, tenant) for the same TTL, and batch handlers authorize once per batch.

## Options

| Key | Default | Meaning |
|---|---|---|
| `Sinew:Access:DecisionCacheTtl` | `00:00:10` | How long an allow or deny decision is reused for the same caller and route |
| `Sinew:Manifest:Enforce` | `true` | Refuse to start when runtime bindings differ from the embedded manifest |

## Testing

The test host runs the real access guard. Assert both the allow and the deny path for every protected route:

```csharp
[Fact]
public async Task Agent_cannot_read_another_customers_order()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(aliceId));

    var ex = await Assert.ThrowsAsync<DispatchException>(() =>
        host.SendAsync(new GetOrderStatus(receipt.OrderId),
                       caller: TestCaller.Agent(supportBotId, actingFor: bobId)).AsTask());

    Assert.Equal(FailureKind.NotFound, ex.Failure);
}

[Fact]
public async Task Background_job_cannot_place_orders()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

    var ex = await Assert.ThrowsAsync<DispatchException>(() =>
        host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.System("importer")).AsTask());

    Assert.Equal(FailureKind.Denied, ex.Failure);
}
```

Add a manifest diff to CI so that widening shows up in review ([manifest](/guide/security/manifest)), and keep cross-tenant tests in your suite ([testing](/guide/testing)).

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [HTTP endpoints](/guide/http)
- [AI agents and MCP tools](/guide/ai)
- [Multi-tenancy](/guide/multi-tenancy)
- [Caller identity and access design](/design/caller-identity-and-access)
- [Threat model](/design/security)
