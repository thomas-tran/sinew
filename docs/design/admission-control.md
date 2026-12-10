---
title: Admission control design
description: "Design of admission, pipeline stage 2: what is built (nesting depth and caller deadline) and the adaptive limiter, priority shedding and rate limits that are not built."
type: design
area: dispatch
verified: 5457b84
---

# Admission control design

::: info Status
Built: the two checks of admission, a nesting-depth limit (`SinewOptions.MaxNestingDepth`, default 16) and refusal of a dispatch whose caller deadline has passed, returned as `FailureKind.Error` (code `max-nesting-depth`) and `FailureKind.Shed` (code `deadline-expired`); and the HTTP deadline taken from the ASP.NET Core request timeout. Tested on .NET 10 and .NET 11. Not built: the adaptive concurrency limiter, priority and tenant-share shedding, `[Admission]`, `[RateLimit]`, the critical queue, `Retry-After`, the `sinew.admission.*` metrics and every `Sinew:Admission:*` key. Those sections are design intent, were not verified against the code, and are marked below. Decision records: [ADR S2](/adr/S2-struct-next-pipeline).
:::

Admission is pipeline stage 2. It decides, before any authorization, validation or handler work, whether a synchronous dispatch should run now. The built stage makes two checks: the nesting depth and the caller deadline. The rest of this page is a design for adaptive limits, priority shedding, tenant fairness and rate limits that is not built.

## What is built

The gate in `src/Sinew/Infrastructure/Gate.cs` runs admission and then the access check for every dispatch, before any user code. It is synchronous and allocates nothing when it allows the call.

| Check | Rule | Result |
|---|---|---|
| Cancellation | A token that is already cancelled throws `OperationCanceledException`; no work starts for a caller that has left. | Exception |
| Nesting depth | A dispatch from inside a handler is refused when the depth is at or above `SinewOptions.MaxNestingDepth` (default 16, minimum 1). | `FailureKind.Error`, code `max-nesting-depth` |
| Deadline | A dispatch is refused when the caller has a `Deadline` that is at or before the current time. | `FailureKind.Shed`, code `deadline-expired` |

Both rejections happen before the dispatch counts as in flight and are recorded on `sinew.dispatch.duration` (outcome `error` and `shed`). Parallel event handlers carry the depth into their child scope; concurrent `SendAsync` calls in one scope share one counter (see the known limitations in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md)).

**HTTP.** `Sinew.AspNetCore` sets the caller deadline from the ASP.NET Core request timeout that applies to the endpoint (`WithRequestTimeout`, `[RequestTimeout]` or the default policy). The timer must run, so `UseRequestTimeouts()` has to be in the pipeline; a policy without the middleware does nothing. A `Shed` failure becomes status 504 for `deadline-expired` and 503 for other shed codes; `max-nesting-depth` is an error and becomes 500. `DispatchProblem.Status` returns 429 for `Shed`; the HTTP adapter uses its own mapping.

A deadline is not copied into a stored message: it stops at the outbox.

## Not built: adaptive admission and rate limits

::: warning Not built
Everything under this heading, up to the end of the page, describes a design. None of it exists in `src/`: there is no `[Admission]` or `[RateLimit]` attribute, no limiter, no priority, no critical queue and no `sinew.admission.*` metric. Do not rely on any name, default or number below. The built behaviour is in the section above.
:::

### Responsibilities

- Enforce caller deadlines at entry and on nested calls.
- Maintain an adaptive concurrency limit per route and per host using a gradient algorithm.
- Shed by priority (`BestEffort`, then `Normal`, then `High`, `Critical` last) and by tenant share.
- Apply named rate limits per user, tenant, agent or route with `System.Threading.RateLimiting`.
- Return fast, exception-free rejections: `DispatchResult` with `FailureKind.Shed`, 503 with `Retry-After` on HTTP (429 for rate limits).
- Turn overload on the consumer side into back-pressure rather than rejection.

### Non-goals

- Edge protection (per-IP limits, WAF, DDoS). Use the platform's edge or ASP.NET Core rate-limiting middleware before routing.
- Outbound resilience (circuit breakers, timeouts, hedging on calls to the payment gateway). That is `Microsoft.Extensions.Resilience` inside handlers.
- Dropping durable messages. Deadlines stop at the outbox.

### Context

Admission runs after telemetry and before the access guard ([dispatcher and pipeline](/design/dispatcher-and-pipeline)). Running before authorization means an overloaded service does not spend CPU on policy evaluation for work it will reject. Rate limits run after the access guard (stage 4) because they need a verified identity. User-facing guidance is in [admission](/guide/hyperscale/admission); the peak-sale walkthrough in architecture section 8.7 is the reference scenario.

### Data structures and contracts

```csharp
[Admission(Priority.Critical), RateLimit("per-user", PermitsPerSecond = 5)]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Admission(Priority.BestEffort)]
public sealed record GetRecommendations(Guid UserId) : IQuery<IReadOnlyList<ProductDto>>;
```

Routes without `[Admission]` are `Normal`. The generator emits, per route, a static admission descriptor (priority, rate-limit policy names, route ID) so the stage does no lookups.

Per-route state (one instance per route, cache-line padded):

| Field | Type | Meaning |
|---|---|---|
| `limit` | `double` | Current adaptive limit |
| `inFlight` | `int` (interlocked) | Admitted and not finished |
| `shortRtt`, `longRtt` | `double` | Fast and slow exponential moving averages of service time |
| `samples` | ring buffer | Sampled completions for the next update |

Host state: `hostLimit`, `hostInFlight`, per-tenant in-flight counters (bounded dictionary with idle eviction), and the current overload level `u = hostInFlight / hostLimit`.

### Algorithms

#### Decision order

For each dispatch at an entry adapter (HTTP, MCP, background job) or on a route with `[Admission]`:

1. **Deadline.** If `caller.Deadline` is set and `deadline − now ≤ 0`, reject `DeadlineExceeded`. If `Admission:DropIfRemainingBelowP50` is on and the remaining time is below the route's p50 service time, reject `DeadlineExceeded` (the call would most likely fail anyway).
2. **Priority threshold.** Compute `u`. Reject if `u ≥ threshold(priority)`:

   | Priority | Admitted while `u` below |
   |---|---|
   | `BestEffort` | 0.50 |
   | `Normal` | 0.75 |
   | `High` | 0.90 |
   | `Critical` | 1.00, then a short queue |

3. **Tenant share.** When `u ≥ Admission:Fairness:Threshold` (0.75), reject if the tenant's in-flight exceeds `hostLimit × w_t / Σ w_active` (weights from the tenant catalog, default 1; active = has in-flight work).
4. **Route limit.** Reject if the route's `inFlight ≥ limit`.
5. **Critical queue.** A `Critical` request rejected only by steps 2 or 4 waits in a bounded FIFO (`Admission:CriticalQueueLength`, 64) for up to `min(remaining deadline, Admission:CriticalQueueTimeout)` (50 ms). Other priorities are never queued.
6. **Admit.** Increment counters; record the start timestamp (`Stopwatch.GetTimestamp()`).

On completion, decrement counters and sample the service time for the limiter.

Nested dispatches (a handler calling `SendAsync`) only run step 1 with the inherited remaining deadline; they are already inside admitted work, and counting them again would double-charge one request. Internal in-process routes without `[Admission]` also run only step 1, which keeps the local fast path within its target (≤ 50 ns added).

#### Deadlines

- Sources: the HTTP binding sets `Deadline` from the ASP.NET Core request timeout for the endpoint (built), or from a trusted upstream header (`Admission:DeadlineHeader`, accepted only from `Service` callers). MCP tool calls use the tool timeout. Background jobs have none unless set.
- The handler's `CancellationToken` is linked to the deadline, so outbound calls stop when it passes. The built gate only compares the deadline at entry; it does not link the token.
- Nested dispatch inherits the remaining deadline. `AsSystem`, which is not built, would keep it.
- **Deadlines stop at the outbox.** Staging an integration event or remote command never copies the deadline into the envelope. A message that genuinely expires gets an expiry from `StageOptions.ExpiresIn` when it is staged (there is no `[Expires]` attribute), and an expired message is refused as `Expired`.

#### Adaptive concurrency: gradient algorithm

The limiter follows the gradient approach: compare recent latency with long-term latency; when recent latency rises, queueing is building, so shrink the limit; when it matches, grow slowly.

```text
on completion(rtt):                               # service time, excludes admission queue wait
  if sampled (every Nth or ≥ Admission:Gradient:SampleWindow elapsed):
    shortRtt = ewma(shortRtt, rtt, α_short)       # α_short = 2 / (10 + 1)
    longRtt  = ewma(longRtt,  rtt, α_long)        # α_long  = 2 / (600 + 1)
    if longRtt / shortRtt > 2:                    # load dropped sharply; let the baseline follow
        longRtt = longRtt * 0.95
    gradient = clamp(Tolerance * longRtt / shortRtt, 0.5, 1.0)     # Tolerance = 1.5
    queue    = clamp(sqrt(limit), 4, 32)          # headroom that lets the limit probe upward
    target   = limit * gradient + queue
    if inFlight < limit / 2 and target > limit:   # app-limited: do not grow on idle capacity
        target = limit
    limit = clamp(limit * (1 − Smoothing) + target * Smoothing, MinLimit, MaxLimit)   # Smoothing = 0.2

on overload signal (handler timeout, dependency throttle, thread-pool starvation):
  limit = max(MinLimit, limit * 0.9)
```

Why these choices:

- `Tolerance = 1.5` lets latency rise 50% above baseline before the limit shrinks, which ignores normal jitter.
- The gradient floor of 0.5 bounds how fast the limit can collapse in one update.
- The `sqrt(limit)` queue term grows the limit when latency is flat, so the limit tracks capacity after a scale-out.
- The app-limited guard stops the limit from inflating at low load, which would make it useless when a burst arrives.

The **host limit** uses the same update with `gradient_host` = the in-flight-weighted mean of route gradients, and `MinLimit`/`MaxLimit` from `Admission:Host:*`. It drives the overload level `u` used for priority shedding, so `BestEffort` routes are shed because the host is saturated, even when their own route limits are not reached.

#### Rate limits

`[RateLimit("per-user", PermitsPerSecond = 5)]` refers to a named policy:

| Policy name | Partition key | Default limiter |
|---|---|---|
| `per-user` | `caller.UserId`, else `ServiceId` | Token bucket, `PermitsPerSecond` tokens per second, burst = `PermitsPerSecond` |
| `per-tenant` | `caller.Tenant` | Token bucket; rate from the tenant catalog's limits, else the attribute |
| `per-agent` | Agent identity plus `ActingFor` | Token bucket |
| `per-route` | Route ID | Token bucket |

Custom policies are configured under `Admission:RateLimits:<name>` (partition source, permits, burst, window type). Limiters are `PartitionedRateLimiter<ICallerContext>` instances with idle-partition eviction, so memory is bounded by active callers.

Limits are per instance. For an approximately cluster-wide limit, `Admission:RateLimits:<name>:Scope = Cluster` divides the configured rate by the number of live instances from the lease store's member heartbeats. Exact distributed limiting needs an external store and is integrated rather than built.

A denial returns `FailureKind.Shed` with reason `RateLimited` and the limiter's `RetryAfter` metadata.

#### Rejection responses

| Reason | `DispatchResult` | HTTP | `Retry-After` |
|---|---|---|---|
| `DeadlineExceeded` | `Shed` | 503, problem type `deadline-exceeded` | None |
| `Overloaded` (steps 2–5) | `Shed` | 503, problem type `overloaded` | `clamp(ceil(Base × (1 + u)), 1, 30)` seconds, ±20% jitter; `Base` = 1 s |
| `TenantOverShare` | `Shed` | 503, problem type `overloaded` | Same as above |
| `RateLimited` | `Shed` | 429, problem type `rate-limited` | From the limiter |

`TrySendAsync` returns these without throwing; endpoint bindings use it, so the overload path does not pay for exceptions. `SendAsync` throws for the same results ([dispatcher and pipeline](/design/dispatcher-and-pipeline)). MCP tool calls return a tool error with the same problem details.

#### Durable messages and consumers

Admission never rejects a durable message. Instead:

1. The consumer host dispatches with a `Workload` caller and no deadline, so step 1 never fires.
2. Priority and tenant checks become **back-pressure**: when the host is over its consumer concurrency, the keyed scheduler stops pulling ([consumer host](/design/consumer-host)); weighted fair queueing per tenant replaces the tenant-share rejection.
3. With `Consumer:AdaptiveConcurrency` (default on at T3–T4), the gradient limiter sizes the consumer's worker pool between 1 and `Consumer:MaxConcurrency`, which protects the consumer's database during a burst.
4. Rate limits on consumer routes wait for a permit instead of rejecting (the message stays unsettled, and its lease is renewed if needed).

A handler on a synchronous route that stages `OrderPlaced` and is then cancelled by its deadline rolls back as a whole: no order, no message. Once committed, the message is delivered whatever happens to the original request.

### Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Flash-sale burst (50× normal) | `u` rises, route gradients fall | `BestEffort` shed at `u ≥ 0.5`, `Critical` admitted to the limit and briefly queued | Critical p99 protected (target: within 2× normal at 3× capacity) |
| Slow dependency (payment gateway) | Route `shortRtt` rises, timeouts | Route limit shrinks; overload signal cuts 10% | Bounded in-flight; no thread-pool starvation |
| Limit collapses after a transient spike | Gradient returns to 1.0 | `sqrt(limit)` headroom grows it back | Recovery without operator action |
| One large tenant floods | Tenant share exceeded at `u ≥ 0.75` | That tenant's excess shed first | Other tenants keep their share |
| Bots on `PlaceOrder` | `per-user` limiter | 429 with `Retry-After` | Per-user fairness |
| Expired deadline in nested call | Step 1 on nested dispatch | Fails fast; caller's transaction rolls back | No work after the caller gave up |
| HTTP timeout after commit | None needed | Message already in outbox | Committed messages never dropped |
| Clients retry in lockstep | Jittered `Retry-After` | Spread retries | Avoids synchronized retry waves |
| Counter drift (missed decrement) | Debug assertion; `inFlight` never below 0 | `try/finally` around every admitted dispatch | Counters consistent |

### Performance considerations

- The admitted path is lock-free: interlocked increments and decrements, one timestamp read, and a sampled limiter update (default 1 in 16 completions, or every 100 ms per route).
- No allocation on admit or reject; rejection results are cached per reason.
- Per-route state is padded to avoid false sharing between hot routes.
- Tenant counters use a bounded concurrent dictionary; above `Admission:Fairness:MaxTrackedTenants` (10,000) the least recently used idle tenants are evicted.
- Design target: admission adds no measurable cost to internal routes beyond the deadline compare; entry-adapter cost is measured in stage 2 benchmarks.

### Configuration

| Key (`Sinew:Admission:*`) | Default | Notes |
|---|---|---|
| `Enabled` | `true` | |
| `Gradient:InitialLimit` | 20 | Per route |
| `Gradient:MinLimit` / `MaxLimit` | 4 / 1,000 | |
| `Gradient:Tolerance` | 1.5 | |
| `Gradient:Smoothing` | 0.2 | |
| `Gradient:SampleWindow` | 100 ms | |
| `Host:InitialLimit` / `MinLimit` / `MaxLimit` | 200 / 20 / 10,000 | |
| `Thresholds:BestEffort` / `Normal` / `High` | 0.50 / 0.75 / 0.90 | `Critical` is 1.0 |
| `CriticalQueueLength` | 64 | |
| `CriticalQueueTimeout` | 50 ms | |
| `DropIfRemainingBelowP50` | `true` | |
| `DeadlineHeader` | none | Accepted only from `Service` callers |
| `Fairness:Threshold` | 0.75 | |
| `Fairness:MaxTrackedTenants` | 10,000 | |
| `RetryAfter:Base` / `Max` | 1 s / 30 s | |
| `RateLimits:<name>:*` | none | Partition, permits, burst, scope |

### Observability

| Metric | Type | Meaning |
|---|---|---|
| `sinew.admission.rejected` | Counter | Tags `route`, `priority`, `reason` (`overload`, `rate_limit` with `policy`, `deadline` with `nested`); the primary overload signal |
| `sinew.admission.limit` | Gauge | Per route and host |
| `sinew.admission.in_flight` | Gauge | Per route and host |
| `sinew.admission.overload` | Gauge | `u` |
| `sinew.admission.rtt` | Gauge | `shortRtt`, `longRtt` per route |
| `sinew.admission.queue.wait` | Histogram | Critical queue wait |

Alerts to start with: any shed on `Critical` routes; `BestEffort` shed sustained over 5 minutes at normal traffic (limit too low or a slow dependency). Each rejection is logged at debug level with the reason, never with the payload.

**Tuning.**
1. Start with defaults and run the load harness at 1×, 2× and 3× expected peak.
2. If `Critical` p99 exceeds 2× normal at 3× load, lower `Thresholds:Normal` or `Gradient:Tolerance`.
3. If the limit oscillates, lower `Smoothing` or raise `SampleWindow`.
4. If `PlaceOrder` returns 503 at normal load, check dependency latency first (architecture section 12), then `MinLimit`.

### Testing

- **Unit:** decision order, thresholds, `Retry-After` computation, nested-call behaviour, and that durable staging never copies a deadline.
- **Property-based:** for random latency traces, the limit stays within `[MinLimit, MaxLimit]`, decreases when latency rises above tolerance, and recovers when it returns to baseline.
- **Simulation:** a queueing model with a simulated dependency whose latency rises with concurrency; the limiter must settle near the knee of the curve.
- **Scale suite:** overload at 3× capacity (architecture section 8.8): `Critical` p99 within 2× of normal and `BestEffort` shed first.
- **Feature tests** with the test host: `TestCaller.User(id)` hitting a rate-limited route receives `FailureKind.Shed` with `RateLimited`.

### Open questions

- Whether priority thresholds should be configurable per route group rather than globally.
- Whether thread-pool queue length and GC pause time should feed the overload signal by default, or stay opt-in.
- An exact cluster-wide rate limiter (which store to integrate) for consumer-side distributed rate limiting at stage 5.
