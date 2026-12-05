# Admission control and load shedding

Admission is the pipeline stage that decides whether a synchronous dispatch runs at all. It drops work whose deadline has already passed, limits in-flight work per route from observed latency, sheds low-priority routes first when the process is overloaded, and applies rate limits per user, tenant or route. Use it so that a flash sale degrades into fast 503s on recommendations instead of slow timeouts on checkout.

## Quick start

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
[Admission(Priority.Critical), RateLimit("per-user", PermitsPerSecond = 5)]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Access(Policy = "Catalog.Read")]
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;                       // Normal by default

[Access(Policy = "Catalog.Read")]
[Admission(Priority.BestEffort)]                                                        // shed first
public sealed record GetRecommendations(Guid UserId) : IQuery<IReadOnlyList<ProductDto>>;
```

```json
{
  "Sinew": {
    "ScaleTier": "T3",
    "Admission": { "Enabled": true, "AdaptiveConcurrency": { "Enabled": true } }
  }
}
```

At T3 and T4 adaptive concurrency is on by default; deadlines and rate limits are on at every tier.

## How it works

Admission is stage 2 of the pipeline, right after telemetry and before the access guard, so rejected work costs almost nothing. For each synchronous dispatch it checks, in order:

1. **Deadline.** If the caller's deadline has passed, the dispatch is dropped.
2. **Shed level.** If the process is overloaded and the route's priority is at or below the current shed level, the dispatch is rejected.
3. **Concurrency limit.** If the route already has as many dispatches in flight as its adaptive limit allows, the dispatch is rejected.

Rate limits run at stage 4, after the access guard, because they partition by the verified caller. The [admission design page](/design/admission-control) has the algorithms in detail.

::: info
Admission applies to synchronous dispatch: HTTP, MCP and in-process calls. Durable messages from a transport are never shed. Under load the consumer host slows down instead: bounded in-memory queues push back on the broker, and the messages wait there.
:::

## Deadlines

Every synchronous request can carry a deadline in `CallerContext.Deadline`. The HTTP binding sets it from the endpoint's ASP.NET Core request timeout:

```csharp
builder.Services.AddRequestTimeouts(o => o.AddPolicy("checkout", TimeSpan.FromSeconds(5)));
app.UseRequestTimeouts();

app.MapCommand<PlaceOrder>("/orders").WithRequestTimeout("checkout");
```

- The `CancellationToken` passed to the handler is cancelled when the deadline passes.
- Nested dispatch inherits the remaining deadline. When `PlaceOrderHandler` sends another command with 200 ms left, that command is dropped at admission if the time is gone, instead of doing work nobody will wait for.
- Expired dispatches return `FailureKind.Shed` with reason `deadline`, which the HTTP binding maps to 504.
- **Deadlines stop at the outbox.** `OrderPlaced`, staged by `PlaceOrderHandler`, does not inherit the request's deadline. Messages that should expire declare it with `[Expires(Seconds = 300)]` and go to quarantine when they do.

## Adaptive concurrency

A fixed thread or connection limit is wrong twice: too high on a bad day, too low on a good one. Each route gets a concurrency limit that follows observed latency, using a gradient algorithm:

- The limiter tracks the minimum latency seen over a long window (the "no queueing" baseline) and a short-window average.
- When short-window latency rises above the baseline by more than the tolerance, the limit shrinks in proportion. When latency is near the baseline, the limit grows slowly.
- Dispatches over the limit are rejected immediately with 503 instead of queueing, which keeps latency for admitted work near the baseline.

| Key | Default | Meaning |
|---|---|---|
| `Admission:AdaptiveConcurrency:Enabled` | `false` at T1–T2, `true` at T3–T4 | Per-route adaptive limits |
| `Admission:AdaptiveConcurrency:InitialLimit` | `20` | Starting limit per route |
| `Admission:AdaptiveConcurrency:MinLimit` | `4` | The limit never drops below this |
| `Admission:AdaptiveConcurrency:MaxLimit` | `1000` | The limit never grows above this |
| `Admission:AdaptiveConcurrency:Tolerance` | `1.5` | Latency ratio above the baseline treated as queueing |
| `Admission:AdaptiveConcurrency:Window` | `00:00:01` | Short measurement window |

The current limit is exported as `sinew.admission.limit` per route. A route whose limit sits at `MinLimit` during normal traffic has a slow dependency, not an admission problem.

## Priority shedding

Each route has a priority from `[Admission(...)]`; the default is `Normal`. A process-wide overload detector sets a **shed level** from thread-pool queue length, the share of routes at their concurrency limit, and CPU:

| Shed level | Rejected priorities | Typical e-commerce effect |
|---|---|---|
| 0 | none | Normal operation |
| 1 | `BestEffort` | Recommendations and "customers also bought" disappear |
| 2 | `BestEffort`, `Normal` | Browsing slows; product pages served from cache |
| 3 | `BestEffort`, `Normal`, `High` | Only checkout and payment routes run |

`Critical` routes are never shed by level; they are rejected only when their own concurrency limit is full. The level drops one step at a time after the detector has seen `Admission:Shedding:CooldownSeconds` (default 5) of healthy readings, so the system does not flap.

Shed requests receive 503 with `Retry-After`. The value is `Admission:RetryAfter` (default 2 s) with random jitter up to double that, so clients that honour it do not return in one wave. Shed dispatches are counted in `sinew.admission.rejected` with `sinew.priority` and `sinew.reason = overload`.

## Rate limits

`[RateLimit(partition, PermitsPerSecond = n)]` applies a token bucket per partition, built on `System.Threading.RateLimiting`:

| Partition | Key |
|---|---|
| `per-user` | `UserId`, or `ServiceId` for service callers |
| `per-agent` | The agent's `ServiceId` |
| `per-tenant` | `Tenant`; limits can come from the tenant catalog |
| `per-route` | One bucket for the route on this instance |
| custom | Registered with `a.RateLimitPartition(...)` |

```csharp
builder.Services.AddSinew(o => o.Admission(a =>
{
    a.RateLimitPartition("per-api-key", caller => caller.Claims.FirstOrDefault(c => c.Type == "api_key")?.Value);
}));

[RateLimit("per-api-key", PermitsPerSecond = 50, Burst = 100)]
public sealed record GetCatalogFeed(string Region) : IQuery<CatalogFeed>;
```

`Burst` defaults to `PermitsPerSecond`. Exceeding the limit returns 429 with `Retry-After` from the limiter.

HTTP and MCP rate limits are **per instance**: ten instances with `PermitsPerSecond = 5` allow up to 50 per second for one user in the worst case. For a strict global limit, enforce it at the API gateway. Consumer-side rate limits (for example, at most 200 calls per second to the payment gateway across the cluster) use leases in the store to split the budget between instances:

```csharp
o.Consumers.RateLimit("payments", permitsPerSecond: 200, scope: RateLimitScope.Cluster);
```

## Tenant fairness

In the marketplace one large seller's import must not starve thousands of small sellers.

- **At admission:** `per-tenant` rate limits and quotas, with per-tenant values from the tenant catalog.
- **In consumers:** weighted fair queueing per tenant. Ready messages are served round-robin across tenants in proportion to each tenant's weight (default 1, set in the catalog), with a per-tenant concurrency cap.

| Key | Default | Meaning |
|---|---|---|
| `Consumers:TenantFairness:Enabled` | `true` when tenancy is configured | Weighted fair queueing across tenants |
| `Consumers:TenantFairness:MaxConcurrencyPerTenant` | 25% of the listener's concurrency | Cap for one tenant |

Throttling is visible in `sinew.tenant.throttled`, tagged with the tenant through the top-N cardinality guard.

## Outbound resilience

Admission protects your service from its callers. Protect it from its dependencies with `Microsoft.Extensions.Resilience` on outbound calls:

```csharp
builder.Services.AddHttpClient<PaymentGatewayClient>()
    .AddStandardResilienceHandler();            // timeout, retry with jitter, circuit breaker (Polly v8)

builder.Services.AddHttpClient<CarrierRatesClient>()
    .AddStandardHedgingHandler();               // hedged requests for latency-sensitive reads
```

For message handlers, prefer the framework's error actions (`RetryInline`, `ThenSchedule`, `CircuitBreaker`) over HTTP-level retries, so retries release the message and keep per-key order. See [error handling](/guide/handlers/error-handling).

## Bounded queues

Every in-memory buffer (local queues, consumer prefetch, keyed lanes, telemetry export) is a bounded `Channel<T>`. When one is full the producer waits, which turns into backpressure on the broker. Memory never grows without limit.

## Peak sale walkthrough

A flash sale drives 50 times normal traffic to one SKU:

1. Shed level rises to 1: `GetRecommendations` returns 503 within microseconds.
2. `PlaceOrder` is admitted up to its adaptive limit; excess gets 503 with `Retry-After`. Per-user rate limits stop bots at 5 orders per second.
3. Admitted orders commit with their outbox rows; client retries hit the idempotency receipt.
4. Inventory consumers keep processing at their own pace; nothing durable is shed.
5. When traffic falls, the level steps down and recommendations return.

## Failure behaviour

| Situation | Result | Metric |
|---|---|---|
| Deadline passed | 504; handler not run | `sinew.admission.rejected{reason=deadline}` |
| Overload | 503 + `Retry-After` | `sinew.admission.rejected{reason=overload}`, `sinew.admission.shed_level` |
| Route limit full | 503 + `Retry-After` | `sinew.admission.rejected{reason=overload}`, `sinew.admission.limit` |
| Rate limit | 429 + `Retry-After` | `sinew.admission.rejected{reason=rate_limit}` |
| In-process `SendAsync` rejected | `DispatchException` with `FailureKind.Shed` | same |

If `PlaceOrder` returns 503 at normal load, the limit is too low or a dependency is slow: check `sinew.admission.limit` and the dependency's latency before raising `MinLimit`.

## Testing

```csharp
await using var host = await TestHost.StartAsync(s => s.AddCatalogModule().AddOrdersModule());

host.Admission.SetShedLevel(1);   // simulate overload

var shed = await Assert.ThrowsAsync<DispatchException>(() =>
    host.SendAsync(new GetRecommendations(aliceId), caller: TestCaller.User(aliceId)).AsTask());
Assert.Equal(FailureKind.Shed, shed.Failure);

var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(aliceId));
Assert.NotEqual(Guid.Empty, receipt.OrderId);    // Critical still admitted
```

Rate limits use `host.Time`, so `host.Time.Advance(TimeSpan.FromSeconds(1))` refills buckets deterministically. Validate the adaptive limiter under real load with the scale suite, not unit tests.

## Related

- [Scale tiers](/guide/hyperscale/scale-tiers)
- [HTTP status codes](/guide/http#status-codes-and-problemdetails)
- [Error handling](/guide/handlers/error-handling)
- [Multi-tenancy](/guide/multi-tenancy)
- [Admission control design](/design/admission-control)
