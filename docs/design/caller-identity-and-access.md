# Caller identity and access design

Every dispatch carries an explicit caller: who is calling, for which tenant, with what deadline. Entry adapters establish it from verified sources only, the access guard checks it against the route's declared access, and resource authorizers check ownership. This page defines the caller model, the adapter rules, policy evaluation and caching, agent identity, system elevation and the threats the design addresses. The user-facing view is in [access](/guide/security/access).

## Responsibilities

- Define `ICallerContext` and how each entry adapter fills it.
- Enforce the route's access level in stage 3 of the [pipeline](/design/dispatcher-and-pipeline): caller present for internal routes; caller kind and policy for protected routes; workload identity for transport-bound routes.
- Cache policy decisions without serving stale grants for longer than a bounded time.
- Run `IResourceAuthorizer<TMessage>` for data-dependent checks in stage 6.
- Represent AI agents as agents acting for a user, never as the user.
- Audit every elevation to `System` and every tenant switch.

## Non-goals

- **Authentication.** Token validation, cookie handling and mTLS belong to ASP.NET Core authentication, the broker's identity system and the IoT broker. The framework consumes their verified results.
- **A policy language.** Policies are ASP.NET Core authorization policies. Sinew evaluates them; it does not define its own rule syntax.
- **Row-level data filtering.** Query filters, row-level security and tenant isolation in business tables are covered in [multi-tenancy](/design/multi-tenancy).

## Context

Entry adapters are the only components that create caller contexts ([component architecture](/diagrams/01-component-architecture.html)). The access guard runs after admission and before validation, so overloaded or expired work is shed before any policy evaluation, and invalid input is never validated for a caller who may not call the route at all. The threat model for the whole framework is in [security](/design/security).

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
    public static CallerContext System(string reason);     // background jobs; reason is audited
    // Other instances are created by entry adapters through internal factories.
    internal string Entry { get; }                         // "http", "consumer", "job", "mcp", "iot", "test"
    internal string? Reason { get; }                       // System callers
    internal ulong ClaimsFingerprint { get; }              // computed once; part of the decision cache key
}
```

| Kind | `UserId` | `ServiceId` | `ActingFor` | `Tenant` source | `Deadline` |
|---|---|---|---|---|---|
| `User` | Subject of the verified user token, or `null` when anonymous | — | — | Tenant resolver (claim, subdomain, route) | Request deadline when set |
| `Service` | — | Client ID of an application token | — | Tenant resolver; header only from allowlisted services | Propagated deadline from the calling service, clamped |
| `Workload` | — | The consuming service's own identity | — | Envelope `tenant`, checked against the workload's allowed tenants | None ([ADR-005](/design/#architecture-decision-records)) |
| `System` | — | `system:{reason}` | — | Explicit through `ForTenant`, otherwise none | None |
| `Agent` | — | The agent's client ID | The user subject the token was issued for | Token claim | MCP request timeout |
| `Device` | — | Device ID verified by the IoT broker | — | Device registry | None |

For `Workload` callers the originating user, when the envelope carries one, is added as an audit-only claim (`sinew/origin-sub`). Audit-only claims are removed from the principal passed to policy evaluation, so they can never grant access.

### Accessor

```csharp
public interface ICallerContextAccessor
{
    ICallerContext Current { get; }                 // throws if no adapter set it
    bool HasCaller { get; }
    void Set(ICallerContext caller);                // once per scope; a second Set with another identity throws
}
```

Registered as scoped. `ICallerContext` itself is registered as a scoped view that reads `accessor.Current` on each property access, so a handler that injects `ICallerContext` sees an elevation made by `AsSystem` for the duration of that call.

### Access descriptor (generated per route)

```csharp
internal readonly record struct AccessDescriptor(
    AccessLevel Level,          // Internal, Protected, Workload
    string? Policy,             // ASP.NET Core policy name
    CallerKinds Callers,        // flags; default User | Service | Workload when [Access] omits Callers
    bool HasResourceAuthorizer,
    int RouteOrdinal);          // index into per-host tables, including the decision cache partition
```

## Algorithms

### Entry adapter rules

1. **Only adapters set identity.** Each adapter calls `ICallerContextAccessor.Set` once, before dispatching. Feature code cannot construct a non-system `CallerContext`.
2. **Identity comes from verified sources only.** HTTP claims after authentication middleware; the transport's authenticated workload identity; the IoT broker's device identity; the validated OAuth token for MCP. Message payloads and envelope headers never establish a caller.
3. **Tenant is resolved, then checked.** The tenant resolver reads a verified source, and the tenant catalog confirms the tenant exists and is active. Unknown or suspended tenants get 404 on HTTP and quarantine (`TenantUnknown`) on messages.
4. **Deadlines are set by the adapter.** HTTP and MCP derive the deadline from the request (and, for `Service` callers only, from a propagated deadline header clamped to `Admission:MaxDeadline`). Consumers and jobs set none.
5. **Raw credentials never enter the context.** Bearer tokens, cookies and API keys are not stored in `Claims`, envelopes or logs. The MCP binding keeps the inbound token in an internal scoped holder solely for token exchange.
6. **No caller, no dispatch.** A dispatch in a scope where no adapter set a caller fails the access guard with `Denied` (detail `no-caller-context`), including on internal routes. A hosted service must create a scope and set `CallerContext.System("job-name")`.

| Adapter | Kind rule |
|---|---|
| ASP.NET Core bindings | `Service` when the token is an application token (for example Entra `idtyp = app`, or no user subject claim), otherwise `User`. The rule is replaceable per host |
| Consumer host | Always `Workload` |
| Background jobs and recurring messages | `System` with the job or schedule name as reason |
| MCP tools | Always `Agent` |
| IoT ingress | Always `Device` |
| Test host | Whatever `TestCaller.*` specifies |

### Access guard

```text
Authorize(route, caller):
 1  if !accessor.HasCaller: deny("no-caller-context")
 2  if route.Level == Internal: allow                       # in-process trust; no policy call
 3  if (route.Callers & flag(caller.Kind)) == 0: deny("caller-kind-not-allowed")
 4  if route.Policy is null: allow                          # Workload routes with no explicit policy
 5  key = (route.RouteOrdinal, caller.Kind, caller.UserId ?? caller.ServiceId, caller.ActingFor,
           caller.Tenant, caller.ClaimsFingerprint)
 6  if cache.TryGet(key, out d) and !d.Expired: return d
 7  principal = caller.ToPrincipal()                        # cached on the context; audit-only claims removed
    result = IAuthorizationService.AuthorizeAsync(principal, resource: null, route.Policy)
 8  d = result.Succeeded ? Allow : Deny(first failure reason)
    if route.Policy not in Access:UncachedPolicies: cache.Set(key, d, Access:DecisionCacheTtl)
 9  return d
```

- Step 2 is the internal-by-default rule: an unbound route is reachable only from code in the same process, and only with an established caller. Whether in-process trust is acceptable is an open security sign-off (architecture section 19).
- Policies are evaluated with `resource: null`. Ownership checks that need data belong in a resource authorizer, not in a policy handler, so policy decisions stay cacheable.
- Transport-bound routes without `[Access]` have an implicit `Workload` level: caller kind `Workload`, no policy. The transport's own ACLs decide who may produce on the destination. Because the `Callers` default is `User | Service | Workload`, a route with `[Access(Policy = ...)]` and no explicit `Callers` is also consumable from a transport; a route that lists `Callers` explicitly must include `Workload` to be consumed.

### Decision cache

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
5. On message routes a deny quarantines the message with reason `Denied`; it is not retried.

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

### Agent identity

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

### System callers and elevation

- `CallerContext.System(reason)` is how background jobs, recurring messages and saga timeouts dispatch. The reason is required and appears in audit records and traces.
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

### Consumer authorization

1. The consumer host's caller is `Workload` with the consuming service's own identity.
2. The envelope's `tenant` extension must be in the set of tenants this workload may serve (from the tenant catalog or configuration). A mismatch quarantines with `TenantForbidden`.
3. The route's access is evaluated like any other: implicit `Workload` level, or the explicit `[Access]` policy (for example one that requires the Orders service's workload claim on a payments command).
4. Optional JWS-signed envelopes ([envelope and codecs](/design/envelope-and-codecs)) let a consumer verify the producer on shared topics where broker ACLs are coarse.

### Why there is no `AsyncLocal`

Caller identity lives in a scoped accessor, not in an `AsyncLocal<T>`.

- `ExecutionContext` flows into anything started from the current context: `Task.Run`, timers, cached `Lazy<T>` initializers, fire-and-forget continuations. An identity stored there leaks into work that outlives the request or belongs to someone else, which is the confused-deputy problem the explicit model exists to prevent.
- A scoped accessor makes the missing-identity case visible: work started outside a scope has no caller and is denied, instead of silently running as whoever last touched the context.
- Tests set the caller explicitly per scope, with no ambient state to reset.

The cost is a rule: concurrent dispatches within one DI scope are not supported, as with `DbContext`. Use a scope per concurrent unit of work.

## Threat cases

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

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Policy evaluation throws (policy store down) | Exception in step 7 | `Denied` with detail `policy-error`; not cached; counted | Fail closed |
| Decision cache full | Capacity check | Second-chance eviction; misses evaluate the policy | Correctness unaffected; only cost rises |
| Audit sink unavailable | Sink throws | Elevated call fails | No unaudited elevation |
| Tenant catalog unavailable | Lookup fails | Cached catalog entries used up to their TTL; then deny or quarantine | No dispatch for an unverified tenant |
| Token expires during a long MCP call | Validated at entry only | Call completes; downstream exchange may fail and surfaces as a handler error | Entry decision was valid when made |
| Second `Set` on the accessor | Accessor check | `InvalidOperationException` | A scope has one adapter-established identity |

## Performance considerations

- Internal routes: one null check, no policy call. This is the path the ≤ 50 ns local target is measured on.
- Protected routes: the cache hit is a striped-dictionary lookup on a struct key; no allocation. Design target: within 10% of the fastest alternative with the same policy, for both allow and deny.
- The principal built for policy evaluation and the claims fingerprint are computed once per caller context, not per dispatch.
- Deny through `TrySendAsync` allocates no exception and no `ProblemDetails` unless the caller reads it.

## Configuration

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `Access:DecisionCacheTtl` | `00:00:10` | Lifetime of cached allow and deny decisions |
| `Access:DecisionCacheMaxEntries` | `100000` | Cache capacity per instance |
| `Access:UncachedPolicies` | `[]` | Policy names that are evaluated on every call |
| `Admission:MaxDeadline` | `00:00:30` | Upper bound for a deadline propagated by a `Service` caller |
| `Envelope:PropagateOriginSubject` | `true` | Carry the originating user's subject as an envelope extension for consumer audit |

## Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.access.denied` | Counter | `route`, `caller_kind`, `reason` |
| `sinew.access.cache` | Counter | `result` (`hit`, `miss`) |
| `sinew.access.evaluation.duration` | Histogram (s) | `policy` |
| `sinew.access.elevations` | Counter | `route`, `reason` |
| `sinew.access.agent_calls` | Counter | `route`, `tool`, `outcome` |

Every deny is logged at Information with route, caller kind, principal ID (redacted per data classification), tenant and reason. Traces carry `sinew.caller.kind` and `sinew.access.outcome`, never claims.

## Testing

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
