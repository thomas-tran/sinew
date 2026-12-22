---
title: Caller identity and access design
description: "Design of caller identity and access: the caller model, entry adapter rules, the access guard and resource authorizers, and the elevation, agent and decision-cache parts that are not built."
type: design
area: security
verified: 5457b84
---

# Caller identity and access design

::: info Status
Built: `ICallerContext`, the six `CallerKind` values, `CallerContext.System(reason)`, `CreateSystemScope(reason)` with its audit log event, the scoped accessor with one identity per scope, the access guard (no caller, caller kind, policy through `IAccessPolicyEvaluator`), the ASP.NET Core policy evaluator that fails closed (a policy that throws or does not exist denies with `policy-denied` and logs event 100), `IResourceAuthorizer<T>`, the HTTP caller (user or service, deadline from the request timeout) for mapped routes and, with `UseSinewCaller()`, for every other endpoint, the consumer host's `Workload` caller, the access check that runs before a stored idempotent response is returned, and `TestCaller`. Tested on .NET 10 and .NET 11. Not built: the access decision cache, `AsSystem` and `ForTenant`, the audit record and sink, the MCP and IoT adapters, the tenant resolver and catalog and their checks, a deadline propagated by a service caller, `Sinew:Access:*` and `Sinew:Admission:MaxDeadline` configuration, the `sinew.access.*` metrics and `Envelope:PropagateOriginSubject`. Those sections are marked and were not verified. Nothing here ran against a real identity provider. Where this page and the [access guide](/guide/security/access) differ, the guide and the code win.
:::

Every dispatch carries an explicit caller: who is calling, for which tenant, with what deadline. Entry adapters establish it from verified sources only, the access guard checks it against the route's declared access, and resource authorizers check ownership. This page defines the caller model, the adapter rules, policy evaluation and caching, agent identity, system elevation and the threats the design addresses. The user-facing view is in [access](/guide/security/access).

## Responsibilities

- Define `ICallerContext` and how each entry adapter fills it.
- Enforce the route's access level in stage 3 of the [pipeline](/design/dispatcher-and-pipeline): a caller present for internal routes; caller kind and policy for protected routes. A consumed message is delivered as a `Workload` caller, and its route is checked like any other.
- Cache policy decisions without serving stale grants for longer than a bounded time (not built).
- Run `IResourceAuthorizer<TMessage>` for data-dependent checks in stage 6.
- Represent AI agents as agents acting for a user, never as the user (the `Agent` kind exists; the MCP binding is not built).
- Audit every elevation to `System` and every tenant switch (not built).

## Non-goals

- **Authentication.** Token validation, cookie handling and mTLS belong to ASP.NET Core authentication, the broker's identity system and the IoT broker. The framework consumes their verified results.
- **A policy language.** Policies are ASP.NET Core authorization policies. Sinew evaluates them; it does not define its own rule syntax.
- **Row-level data filtering.** Query filters, row-level security and tenant isolation in business tables are covered in [multi-tenancy](/design/multi-tenancy).

## Context

Entry adapters are the only components that create caller contexts ([component architecture](/design/#component-map)). The access guard runs after admission and before validation, so overloaded or expired work is shed before any policy evaluation, and invalid input is never validated for a caller who may not call the route at all. The threat model for the whole framework is in [security](/design/security).

## Data structures

### Caller context

```csharp
public interface ICallerContext
{
    CallerKind Kind { get; }                // User, Service, Workload, System, Agent, Device
    string? UserId { get; }
    string? ServiceId { get; }
    string? Tenant { get; }
    DateTimeOffset? Deadline { get; }
    string? ActingFor { get; }              // agents: the user the agent serves
    IReadOnlyList<Claim> Claims { get; }
}

public sealed class CallerContext : ICallerContext
{
    public static CallerContext System(string reason);     // background jobs; the reason is required
    // Other instances are created by entry adapters through internal factories.
    internal string Entry { get; }                         // "http", "consumer", "job", "test" (stored, not read yet)
    internal string? Reason { get; }                       // System callers
}
```

What the built adapters set:

| Kind | `UserId` | `ServiceId` | `Tenant` | `Deadline` |
|---|---|---|---|---|
| `User` (HTTP) | The `sub` or name-identifier claim | none | none | The ASP.NET Core request timeout, when one applies |
| `Service` (HTTP) | none | The `client_id`, `azp` or `appid` claim, else the subject | none | As for `User` |
| `Workload` (consumer host) | none | `consumer:{name}` | The envelope `tenant`, unchecked | none |
| `System` | none | `system:{reason}` | none | none |
| `Agent`, `Device` | No built adapter; code and `TestCaller` can create them | | | |

The design adds a tenant resolver (claim, subdomain or route), an `ActingFor` filled from an agent token, and a deadline propagated by a `Service` caller. None of these is built. `ActingFor` is set only by `TestCaller.Agent`.

Not built: for `Workload` callers, the originating user carried in the envelope as an audit-only claim (`sinew/origin-sub`), removed from the principal passed to policy evaluation so it can never grant access.

### Accessor

```csharp
public interface ICallerContextAccessor
{
    ICallerContext Current { get; }                 // throws if no adapter set it
    bool HasCaller { get; }
    void Set(ICallerContext caller);                // a second Set with another identity throws InvalidOperationException
}
```

Registered as scoped. A second `Set` with the same kind, IDs, tenant, deadline and claims is accepted. `ICallerContext` itself is registered as a scoped view that reads `accessor.Current` on each property access.

### Access facts (generated per route)

The generator writes the access facts of a route into its `RouteDescriptor`:

- `Access`: `AccessLevel.Internal` for a message without `[Access]`, `AccessLevel.Protected` for one with it. There is no separate workload level.
- `Policy`: the ASP.NET Core policy name, or `null`.
- `Callers`: the `CallerKinds` flags, `User | Service | Workload` when `[Access]` omits `Callers`; `None` on an internal route.
- `HasResourceAuthorizer`.

The design also names a route ordinal as the key of the decision cache; neither exists.

## Algorithms

### Entry adapter rules

1. **Only adapters set identity.** Each adapter calls `ICallerContextAccessor.Set` once, before dispatching. Feature code cannot construct a non-system `CallerContext`.
2. **Identity comes from verified sources only.** HTTP claims after authentication middleware; the transport's authenticated workload identity; the IoT broker's device identity; the validated OAuth token for MCP. Message payloads and envelope headers never establish a caller.
3. **Tenant is resolved, then checked (not built).** The design has a tenant resolver read a verified source and a tenant catalog confirm that the tenant exists and is active, with 404 on HTTP and quarantine (`TenantUnknown`) on messages. Today the HTTP adapter sets no tenant, and the consumer host takes the tenant from the envelope without a check.
4. **Deadlines are set by the adapter.** HTTP derives the deadline from the ASP.NET Core request timeout that applies to the endpoint, when the timeout middleware is running. Consumers and jobs set none. Not built: MCP deadlines, and for `Service` callers a propagated deadline header clamped to `Admission:MaxDeadline`.
5. **Raw credentials never enter the context.** `Claims` holds the verified claims of the principal, not the bearer token, cookie or API key. The MCP binding, which would keep the inbound token in an internal scoped holder solely for token exchange, is not built.
6. **No caller, no dispatch.** A dispatch in a scope where no adapter set a caller fails the access guard with `Denied` (detail `no-caller-context`), including on internal routes. A hosted service creates its scope with `CreateSystemScope("job-name")`. There is no default system caller: with one, an entry point that forgot to set a caller would run as the system instead of being denied.

| Adapter | Kind rule |
|---|---|
| ASP.NET Core bindings | `User` when the principal has a subject and the token does not say `idtyp = app`, otherwise `Service`; a principal with neither subject nor client ID has no caller. An Entra app-only token on the allowlist maps to `Service` first ([Entra app-only callers](/guide/security/entra-app-only)). The rule is not replaceable per host |
| `UseSinewCaller()` | The rule of the row above, for endpoints that Sinew did not map ([below](#endpoints-that-sinew-did-not-map)) |
| Consumer host | Always `Workload` |
| Background jobs | `System`, from `CreateSystemScope(reason)`, which the job's own code calls. No framework component does this for recurring messages or saga timeouts; those arrive through the consumer host as `Workload` |
| MCP tools | Always `Agent` (adapter not built) |
| IoT ingress | Always `Device` (adapter not built) |
| Test host | Whatever `TestCaller.*` specifies |

### Endpoints that Sinew did not map

`UseSinewCaller()` covers MVC controllers, Razor Pages and hand-written minimal API handlers. It is a middleware that does not read the user. It replaces the selected endpoint with one of the same route, order, metadata and name whose delegate first sets the caller and then runs the original delegate. `HttpCaller.From(HttpContext, ...)` computes the caller for it and for the mapped routes, so there is one copy of the rules.

| Alternative | Why not |
|---|---|
| A middleware that sets the caller itself | Authorization can replace the user after it, when an endpoint names its own authentication scheme. Placed too early, it would dispatch as the user of the default scheme, with no error |
| An MVC filter | Controllers and Razor Pages only, and it needs MVC options |
| An endpoint filter | Minimal APIs and controllers, not Razor Pages, and it must be added to each group |
| An accessor that reads `IHttpContextAccessor` | An `AsyncLocal`, which this design [rejects](#why-there-is-no-asynclocal) |

Invariants: an unauthenticated request, or a token that names nobody, sets no caller, so the guard denies its dispatches. A caller already set for the scope is kept. An endpoint of `MapCommand` or `MapQuery` is not replaced. A wrong place in the pipeline can only lose the caller (before routing), never change it. A SignalR hub method has a scope of its own and no adapter.

### Access guard

```text
Authorize(route, caller):
 1  if !accessor.HasCaller: deny("no-caller-context")
 2  if route.Level == Internal: allow                       # in-process trust; no policy call
 3  if (route.Callers & flag(caller.Kind)) == 0: deny("caller-kind-not-allowed")
 4  if route.Policy is null: allow                          # Workload routes with no explicit policy
 5  d = IAccessPolicyEvaluator.EvaluateAsync(route.Policy, caller)   # no cache is built; evaluated on every call
 6  return d.Allowed ? allow : deny("policy-denied")
```

Before step 1 the gate refuses a dispatch that is too deep or whose caller deadline has passed ([admission control](/design/admission-control)). When a policy is named and no evaluator is registered, step 5 denies with `no-policy-evaluator`. A caller kind outside the `CallerKind` values is never allowed on a protected route.

- Step 2 is the internal-by-default rule: a route without `[Access]` runs for any established caller of any kind. `MapCommand` and `MapQuery` refuse to map such a route to HTTP at startup. Whether in-process trust is acceptable is an open security sign-off (architecture section 19).
- Policies are evaluated with `resource: null`, over a principal rebuilt from the caller's claims. Ownership checks that need data belong in a resource authorizer, not in a policy handler.
- There is no implicit `Workload` level. A consumed event whose route has no `[Access]` is internal and accepts the consumer host's `Workload` caller. Because the `Callers` default is `User | Service | Workload`, a route with `[Access(Policy = ...)]` and no explicit `Callers` is also consumable from a transport; a route that lists `Callers` explicitly must include `Workload` to be consumed. A batch handler is called by the consumer host directly, so no `[Access]` check applies to it. The transport's own ACLs decide who may produce on the destination.

### Repeated idempotency key

An HTTP route made idempotent with `WithIdempotency()` answers a repeat of a committed key and request with the stored response, and the handler does not run. That skips the dispatch, so the endpoint runs the access steps first through the internal `IAccessCheck` (implemented by the dispatcher): the nesting and deadline checks, the caller, caller kind and policy checks of the guard, and the route's resource authorizer. A caller whose access was withdrawn since the first request gets the denial instead of the stored response. Validation is not repeated, because the request hash matches the one that already passed it. A replayed response carries the header `Idempotent-Replayed: true`.

Only requests that have a caller reach the receipt. An anonymous request takes the plain path and is denied there. The receipt scope names the route and the caller, so a key is private to one caller on one route.

### Not built: Decision cache

::: warning Not built
The decision cache is design intent. It does not exist in `src/` and was not verified. Do not rely on any name, key or default in this section.
:::

| Property | Design |
|---|---|
| Key | Route ordinal, caller kind, principal ID, `ActingFor`, tenant, claims fingerprint (64-bit hash of the sorted claim type and value pairs, computed once per context) |
| Values | Allow, or Deny with reason; both cached |
| Lifetime | `Access:DecisionCacheTtl` (10 s) for HTTP and MCP callers; the same TTL per (workload identity, route, tenant) for consumers |
| Capacity | `Access:DecisionCacheMaxEntries` (100,000) per instance; striped dictionary with second-chance eviction |
| Invalidation | Time only. A refreshed token with different claims has a different fingerprint, so it misses the cache |
| Not cached | Policies listed in `Access:UncachedPolicies`; evaluations that threw |

Revocation latency is bounded by the token's own lifetime (tokens are validated statelessly) plus at most one cache TTL. Batch handlers evaluate the policy once per batch, because every message in a batch shares the caller, route and tenant.

### Resource authorization

1. Runs in stage 6, after validation, so the authorizer sees a valid message.
2. `IResourceAuthorizer<TMessage>.AuthorizeAsync(message, caller, ct)` returns `AuthorizationOutcome`: allow, deny or not found.
3. Deny maps to `FailureKind.Denied` (403). Not found maps to `FailureKind.NotFound` (404); authorizers for "own resource" checks should return not found for other users' resources, so the response does not reveal that the resource exists.
4. Outcomes are never cached: they depend on data.
5. On message routes there is no `Denied` reason. A denial in the consumer is an exception, which the failure policy retries like any other failure; the default then refuses the message as `RetriesExhausted`.

```csharp
public sealed class OwnOrdersOnly(OrdersDb db) : IResourceAuthorizer<GetOrderStatus>
{
    public async ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus query, ICallerContext caller, CancellationToken ct)
    {
        var customer = caller.Kind == CallerKind.Agent ? caller.ActingFor : caller.UserId;
        var owner = await db.Orders.Where(o => o.Id == query.OrderId).Select(o => (string?)o.CustomerId.ToString()).SingleOrDefaultAsync(ct);
        return owner is not null && owner == customer ? AuthorizationOutcome.Allow : AuthorizationOutcome.NotFound;
    }
}
```

### Not built: Agent identity

::: warning Not built
The `Agent` caller kind and `TestCaller.Agent` exist, and a route can list `CallerKinds.Agent`. The MCP binding, protected resource metadata, audience validation, token exchange and per-call agent audit described here are design intent. They do not exist in `src/` and were not verified.
:::

MCP tool calls follow the MCP authorization specification (2026-07-28):

```mermaid
sequenceDiagram
    participant A as Support assistant (agent)
    participant AS as Authorization server
    participant O as Orders (MCP binding)
    participant P as Payments (downstream)
    A->>AS: Request token for Orders (resource indicator), on behalf of the user
    AS-->>A: Access token: aud = Orders, sub = user, azp = agent, scopes
    A->>O: tools/call get_order_status + bearer token
    O->>O: Validate issuer, audience, expiry, scopes; build CallerContext(Agent)
    O->>O: Dispatch GetOrderStatus (Callers includes Agent; policy; OwnOrdersOnly)
    O->>AS: Token exchange (RFC 8693 or Entra on-behalf-of) when a downstream call is needed
    AS-->>O: New token: aud = Payments
    O->>P: Call with the exchanged token (inbound token never forwarded)
```

1. The MCP binding acts as an OAuth resource server and publishes its protected resource metadata, as the specification requires, so agents can discover the authorization server.
2. The token must be issued for this service: the binding rejects any token whose audience is not the service's resource identifier. A token issued for another MCP server cannot be replayed here.
3. The caller context is `Agent`, with `ServiceId` = the agent's client ID and `ActingFor` = the user subject.
4. **Effective permissions are an intersection.** The route must list `CallerKinds.Agent`; the token must carry the tool's scope; and the route's policy is evaluated against a principal built from the token, which contains the user's identity and only the delegated scopes and claims the authorization server put in that token, plus `sinew/caller-kind = agent` and `sinew/agent-id`. The agent never gets the user's full privileges.
5. **No passthrough.** The inbound token is never forwarded. Downstream HTTP calls made while handling an agent call obtain a separate token through token exchange (RFC 8693, or Microsoft Entra on-behalf-of). Durable messages carry no token at all; the receiving service sees a `Workload` caller.
6. Every agent call is audited with agent ID, user, tool, route, tenant and decision. A new agent-callable route appears in the manifest diff as a widening.

### System callers

`CreateSystemScope(reason)` on `IServiceScopeFactory` and `IServiceProvider` is how a background job dispatches. It checks the reason, creates a scope, sets `CallerContext.System(reason)` and writes event ID 3 with the reason to the log category `Sinew.Audit`. The service ID of the caller is `system:{reason}`. If the caller cannot be set, the scope is disposed and the error is thrown.

| Alternative | Why not |
|---|---|
| A default system caller for a scope without one | It turns "no caller, no dispatch" into "no caller, run as the system" for every entry point that forgot to set one |
| An option that turns that default on | The same, and the setting is far from the code it affects |
| A method that runs a delegate in a scope | It hides the scope that `DbContext` and other scoped services share, and adds a second shape for the same thing |
| `dispatcher.AsSystem(reason)` (below) | It elevates inside a scope that has another caller, and needs the audit record with the origin first |

`CallerContext.System(reason)` with `ICallerContextAccessor.Set` still works and writes no audit event.

### Not built: Elevation

::: warning Not built
`AsSystem`, `ForTenant`, the audit record below, `IAuditSink` and the manifest `systemElevations` entry are design intent. They do not exist in `src/` and were not verified. The `Sinew.Audit` category has one event, from `CreateSystemScope`.
:::

- `dispatcher.AsSystem(reason)` returns a dispatcher bound to a `System` context whose origin is the current caller. For the duration of each call it pushes the elevated context onto the scope's caller stack and pops it afterwards, so nested calls and injected `ICallerContext` see `System`.
- The target route must accept `System` in `Callers`; otherwise the call is denied. Elevation is never implicit.
- `ForTenant(tenantId)` is allowed only when the effective caller is `System`, and only for an active tenant in the catalog.
- The generator records `AsSystem` call sites with constant reasons as `systemElevations` in the [manifest](/design/manifest); a non-constant reason is recorded as dynamic.

Audit record, written for every elevation and tenant switch:

```json
{
  "event": "sinew.audit.elevation",
  "time": "2026-12-05T10:15:30.123Z",
  "route": "payments.void-payment",
  "reason": "compensate-cancelled-order",
  "origin": { "kind": "User", "userId": "c-8a1f", "tenant": "seller-42" },
  "effective": { "kind": "System", "tenant": "seller-42" },
  "correlationId": "0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d",
  "outcome": "allowed"
}
```

Audit events go to the `Sinew.Audit` log category and as an event on the current activity. Hosts that need tamper-evident storage register an `IAuditSink`, which the framework calls before the elevated dispatch proceeds; if the sink fails, the elevated call fails.

### Not built: Consumer authorization

::: warning Not built
The consumer host runs handlers with a `Workload` caller and the route access applies as for any call. The tenant allow-list check (`TenantForbidden`), the tenant catalog and signed envelopes are design intent and were not verified.
:::

1. The consumer host's caller is `Workload` with the consuming service's own identity.
2. The envelope's `tenant` extension must be in the set of tenants this workload may serve (from the tenant catalog or configuration). A mismatch quarantines with `TenantForbidden`.
3. The route's access is evaluated like any other: internal when it has no `[Access]`, otherwise the caller kinds and policy of `[Access]`. The consumer's `Workload` caller has no claims, so a policy cannot depend on the producer's claims.
4. Optional JWS-signed envelopes ([envelope and codecs](/design/envelope-and-codecs)) let a consumer verify the producer on shared topics where broker ACLs are coarse.

### Why there is no `AsyncLocal`

Caller identity lives in a scoped accessor, not in an `AsyncLocal<T>`.

- `ExecutionContext` flows into anything started from the current context: `Task.Run`, timers, cached `Lazy<T>` initializers, fire-and-forget continuations. An identity stored there leaks into work that outlives the request or belongs to someone else, which is the confused-deputy problem the explicit model exists to prevent.
- A scoped accessor makes the missing-identity case visible: work started outside a scope has no caller and is denied, instead of silently running as whoever last touched the context.
- Tests set the caller explicitly per scope, with no ambient state to reset.

The cost is a rule: concurrent dispatches within one DI scope share one caller and one nesting counter, as with `DbContext`. Use a scope per concurrent unit of work.

## Threat cases

Rows that depend on a control marked "Not built" above (the decision cache, elevation, audit, the tenant catalog, agent tokens) describe the design. The code does not enforce them today.

| Threat | Vector | Control | Residual risk |
|---|---|---|---|
| Forged caller | Identity header or payload field such as `customerId` | Identity only from adapters (rule 2); handlers read `ICallerContext`, never payload identity | A handler that trusts a payload field anyway; caught in review |
| Forged tenant in a message | Producer sets `tenant` to another tenant | Tenant checked against the workload's allowed tenants; dedupe and idempotency keys include tenant | A producer allowed for both tenants can mislabel; signatures narrow this |
| Confused deputy in nested calls | Handler calls a more privileged route | Nested calls inherit the caller; elevation only through audited `AsSystem` on routes that accept `System` | Overly broad `System` routes; visible in the manifest |
| Over-privileged agent | Agent uses a user token with full rights | Audience-bound token; intersection of route callers, tool scope and policy; no passthrough | Policies written without considering agents; agent claims let policies distinguish |
| Token replay across services | Agent sends a token issued for another service | Audience validation | None beyond token theft within its lifetime |
| Stale grant after revocation | Role removed while a decision is cached | TTL ≤ 10 s plus token lifetime; fingerprint changes with claims | Up to one TTL of continued access |
| Background job runs as a user | Identity leaks through ambient context | No `AsyncLocal`; jobs must set `System` with a reason | None |
| Elevation abuse | Handler wraps everything in `AsSystem` | Target must accept `System`; every elevation audited and listed in the manifest | Reviewer fatigue |
| Cross-tenant access through `ForTenant` | Non-system code switches tenant | `ForTenant` only for `System` callers; audited; catalog check | Compromised system job |
| Existence probing | Caller tries IDs to learn which orders exist | Resource authorizers return `NotFound` | Timing differences |

## Concurrency and failure analysis

Rows that depend on a control marked "Not built" above (the decision cache, elevation, audit, the tenant catalog, agent tokens) describe the design. The code does not enforce them today.

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Policy evaluation throws (policy store down) | Exception in step 5 | `Denied` with code `policy-denied`; the ASP.NET Core evaluator logs the exception (event 100) | Fail closed |
| Decision cache full | Capacity check | Second-chance eviction; misses evaluate the policy | Correctness unaffected; only cost rises |
| Audit sink unavailable | Sink throws | Elevated call fails | No unaudited elevation |
| Tenant catalog unavailable | Lookup fails | Cached catalog entries used up to their TTL; then deny or quarantine | No dispatch for an unverified tenant |
| Token expires during a long MCP call | Validated at entry only | Call completes; downstream exchange may fail and surfaces as a handler error | Entry decision was valid when made |
| Second `Set` on the accessor | Accessor check | `InvalidOperationException` | A scope has one adapter-established identity |

## Performance considerations

Rows that depend on a control marked "Not built" above (the decision cache, elevation, audit, the tenant catalog, agent tokens) describe the design. The code does not enforce them today.

- Internal routes: no policy call.
- Protected routes: the cache hit is a striped-dictionary lookup on a struct key; no allocation. Design target: within 10% of the fastest alternative with the same policy, for both allow and deny.
- The principal built for policy evaluation and the claims fingerprint are computed once per caller context, not per dispatch.
- A dispatch with no caller returns a failure object built once, so it allocates none.

## Not built: Configuration

::: warning Not built
None of the keys below is read by the code. There is no `Sinew:Access` or `Sinew:Admission` section.
:::

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `Access:DecisionCacheTtl` | `00:00:10` | Lifetime of cached allow and deny decisions |
| `Access:DecisionCacheMaxEntries` | `100000` | Cache capacity per instance |
| `Access:UncachedPolicies` | `[]` | Policy names that are evaluated on every call |
| `Admission:MaxDeadline` | `00:00:30` | Upper bound for a deadline propagated by a `Service` caller |
| `Envelope:PropagateOriginSubject` | `true` | Carry the originating user's subject as an envelope extension for consumer audit |

## Not built: Observability

::: warning Not built
None of the signals below is emitted. The metrics that exist are in the [metrics reference](/reference/metrics).
:::

| Signal | Type | Tags |
|---|---|---|
| `sinew.access.denied` | Counter | `route`, `caller_kind`, `reason` |
| `sinew.access.cache` | Counter | `result` (`hit`, `miss`) |
| `sinew.access.evaluation.duration` | Histogram (s) | `policy` |
| `sinew.access.elevations` | Counter | `route`, `reason` |
| `sinew.access.agent_calls` | Counter | `route`, `tool`, `outcome` |

Every deny is logged at Information with route, caller kind, principal ID (redacted per data classification), tenant and reason. Traces carry `sinew.caller.kind` and `sinew.access.outcome`, never claims.

## Testing

Rows that depend on a control marked "Not built" above (the decision cache, elevation, audit, the tenant catalog, agent tokens) describe the design. The code does not enforce them today.

- **Default deny:** every bound route in a sample service is called with no caller, with each disallowed caller kind and with a failing policy; all must be denied.
- **Bypass tests:** attempts to set identity through headers, payload fields and a second accessor `Set`.
- **Cross-tenant tests:** the conformance kit includes forged-tenant envelopes and `ForTenant` from non-system callers for every store and transport.
- **Agent tests:** `TestCaller.Agent(agentId, actingFor: userId)` against routes with and without `CallerKinds.Agent`, with missing scopes, and with resource authorizers that compare `ActingFor`.
- **Cache tests:** TTL expiry with a fake `TimeProvider`; claims changes produce misses.
- **Audit tests:** every `AsSystem` and `ForTenant` path produces exactly one audit record; a failing sink blocks the call.

## Open questions

- Security sign-off on internal-by-default routes trusting any in-process caller with an established context.
- Whether the originating user's subject should travel in clear envelope headers by default, or be hashed.
- Whether `Service` callers may propagate deadlines at all, or only `User` requests set them.

## Related

- [Access guide](/guide/security/access)
- [Security design](/design/security)
- [Multi-tenancy design](/design/multi-tenancy)
- [AI agents and MCP tools](/guide/ai)
- [Dispatcher and pipeline](/design/dispatcher-and-pipeline)
