---
title: Access policy and caller identity
description: How the access guard decides who may call a route, what a caller context is, and how resource authorizers and denials behave.
type: concept
area: security
verified: develop 7e4c371
---

# Access policy and caller identity

::: info Status
Built. Tested on .NET 10 and .NET 11 (`Sinew`, `Sinew.Abstractions`, `Sinew.AspNetCore`). Verified against: unit and integration tests with a test authentication handler. Not verified: a real identity provider, tokens from non-Entra providers, and the consumer host's caller identity under a real broker. Not built, and therefore not described as features here: `AsSystem` and `ForTenant` elevation, an access decision cache, a manifest enforcement option, MCP and device entry adapters, and a build-time check that stops an internal route from being bound (`MapCommand` and `MapQuery` check at startup instead).
:::

Every route has an access level, and the dispatcher checks it on every dispatch, whichever way the call arrives. A route is internal until you mark its message with `[Access]`. The guard is not deny by default. It denies a dispatch that has no caller context, and on a route with `[Access]` it denies a caller kind that is not listed, a named policy with no evaluator, and a policy that does not allow. It allows any caller context, of any kind, to call an internal route. [What the guard does not check](#what-the-guard-does-not-check) lists the gaps.

## Definition

An **access guard** is the first check of the dispatch pipeline after admission. A **caller context** is the identity of whoever is making a call (kind, user or service ID, tenant, deadline, claims), set by the entry adapter before dispatch. A **resource authorizer** is an optional per-message class that decides whether this caller may use this record. See the [glossary](/reference/glossary).

## Context

The guard sits before validation. Without it, anything that can reach a dispatcher could call any handler. With it, the rule for each route is written next to the message and is visible in the [route manifest](/guide/security/manifest).

## Concepts

### Caller kind

`CallerKind` has the values `User`, `Service`, `Workload`, `System`, `Agent` and `Device`. `CallerKinds` is the matching flags enum used in `[Access]`. The ASP.NET Core binding produces `User` and `Service` callers, for mapped routes and, with [`UseSinewCaller()`](/guide/http#controllers-and-hand-written-endpoints), for controllers and hand-written endpoints, and `CallerContext.System(reason)` produces a `System` caller. The messaging consumer host runs each received event and each batch as a `Workload` caller with service ID `consumer:{name}`, no claims, and the tenant from the message envelope. No built entry adapter sets `Agent` or `Device`; code and `TestCaller` can create them.

### Access level

| Level | How you get it | Who may call |
|---|---|---|
| Internal | A message without `[Access]` | Any dispatch that has a caller context, whatever its kind |
| Protected | A message with `[Access]` | Callers whose kind is in `Callers`, and who satisfy `Policy` when one is set |

### Properties of `[Access]`

| Property | Type | Default | Meaning |
|---|---|---|---|
| `Policy` | `string?` | `null` | Name of an ASP.NET Core authorization policy. When `null`, the caller kind check alone decides |
| `Callers` | `CallerKinds` | `User`, `Service` and `Workload` | Caller kinds allowed to call the route. `System`, `Agent` and `Device` are opt-in |

## How it works

For each dispatch the guard checks in this order and stops at the first failure. The order of all pipeline stages is on [middleware](/guide/handlers/middleware#the-pipeline).

1. The nesting depth is below `SinewOptions.MaxNestingDepth`.
2. The caller's deadline, if any, has not passed.
3. A caller context is set. Without one the dispatch is denied with the code `no-caller-context`.
4. An internal route is allowed here.
5. The caller kind is in `Callers`, else denied with `caller-kind-not-allowed`. A kind outside the `CallerKind` values is never in `Callers`.
6. When `Policy` is set, an `IAccessPolicyEvaluator` is registered, else denied with `no-policy-evaluator`. A missing evaluator never allows.
7. The evaluator allows the policy, else denied with `policy-denied`. `Sinew.AspNetCore` registers an evaluator over `IAuthorizationService`; it rebuilds the principal from the caller's claims and denies when the policy store fails or the policy name is unknown.
8. After validation, the route's `IResourceAuthorizer<TMessage>` runs, if one exists.

Nested dispatch from a handler uses the same caller context.

### What the guard does not check

- **A route without `[Access]`.** It runs for any caller context of any kind. `MapCommand` and `MapQuery` refuse at startup to map such a route to HTTP, but nothing stops in-process code, a controller, a job or a message handler from dispatching it.
- **`[Access]` without `Policy`.** Only the caller kind is checked. The default `Callers` includes `Workload`, so an event route with a default `[Access]` accepts every message the consumer host delivers.
- **Who the caller is.** The guard trusts the caller context it is given. `ICallerContextAccessor.Set` accepts any `ICallerContext`, so code in the process can dispatch as any caller.
- **Handlers wired by hand.** A delegate passed to `MessageConsumer.Handle` or `HandleBatch` is not a route, so `[Access]` on its contract is not checked. `Subscribe`, `SubscribeBatch` and `SubscribeSagas` do check it.

## Using it

Mark the message with `[Access(Policy = "...", Callers = ...)]`, register the policy with `AddAuthorizationBuilder().AddPolicy(...)`, and call `AddSinewAspNetCore()` so the evaluator exists. Compiled examples are in `samples/ShopApi` and on the [HTTP endpoints](/guide/http) page.

### Background jobs

A background service, a job or start-up code has no user, so a dispatch or a `PublishAsync` in it is denied with `no-caller-context`. Create its scope with `CreateSystemScope`, an extension method on `IServiceScopeFactory` and `IServiceProvider`:

<<< @/../samples/DocSamples/Handlers.cs#nightly-job{csharp}

- The caller of the scope is `CallerContext.System("nightly-stock-audit")`. The guard still applies: a route with `[Access]` must list `System` in `Callers`, and its policy must allow it.
- The reason is required. A blank one throws `ArgumentException` before a scope exists.
- Each call writes event ID 3 at level Information to the log category `Sinew.Audit`, with the reason. Use a constant such as the job name, never personal data. Keep the category enabled, because the log is the only record.
- Create a scope for each run and dispose it. The scope of a request keeps its own caller, so do not use a system scope to get around a denial in a request.

There is no default system caller, and no option to turn one on. With a default, an entry point that forgot to set a caller would run as the system instead of being denied, and an anonymous request to a hand-written endpoint is such an entry point.

### Resource authorization

`IResourceAuthorizer<TMessage>` is found by the generator, so nothing is registered. It returns an `AuthorizationOutcome`, which is an enum:

| Value | Maps to | HTTP status |
|---|---|---|
| `Allow` | Continue | n/a |
| `Deny` (the zero value, so an uninitialised result fails closed) | `FailureKind.Denied` | 403 |
| `NotFound` | `FailureKind.NotFound` | 404 |

Use `NotFound` when saying that the record exists would leak information, such as another customer's order.

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `SinewOptions.MaxNestingDepth` | `16` | 1 or more | Deepest nested dispatch |
| `EntraAppOnlyOptions` | see [Entra app-only callers](/guide/security/entra-app-only) | n/a | Maps app-only tokens to a service caller |

All option names are in the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | What the caller sees | What you do |
|---|---|---|---|
| No caller context | Denies the dispatch | `DispatchFailedException` with `Kind` `Denied`, code `no-caller-context` | Set a caller in the entry adapter or job |
| Caller kind not allowed | Denies | `Denied`, code `caller-kind-not-allowed` | Add the kind to `Callers` only if the route should accept it |
| Policy denies | Denies; the policy expression is not returned | `Denied`, code `policy-denied` | Fix the caller's claims or the policy |
| No policy evaluator registered | Denies | `Denied`, code `no-policy-evaluator` | Call `AddSinewAspNetCore()` or register `IAccessPolicyEvaluator` |
| Policy store throws | Denies and logs | `Denied` | Fix the store |
| HTTP, unauthenticated | ProblemDetails | 401 | Send a valid token |
| HTTP, authenticated but denied | ProblemDetails | 403 | As above |

`TrySendAsync` returns the failure in a `DispatchResult` instead of throwing.

## Security considerations

| Item | Behaviour |
|---|---|
| Default | Routes are internal until `[Access]`. An internal route still needs a caller context but accepts any kind. `MapCommand` and `MapQuery` refuse to map one; do not expose one through any other binding |
| Widening | Adding a caller kind or removing a policy widens access. Catch it with `sinew manifest check` in CI |
| Tenant | The tenant is part of the caller context; see [multi-tenancy](/guide/multi-tenancy) |
| Logging | A denial is logged as event 4 at Warning, with the route, the caller kind and the reason. The user ID and the policy expression are not in it |
| Authentication schemes of a policy | Not run by a dispatch: the caller is already known. Put `RequireAuthorization` on the endpoint. Sinew logs event 104 once for such a policy |
| `RequireAuthenticatedUser` in a policy | Passes for the `Workload` caller of a received message, which has no claims. Require a claim, or leave `Workload` out of `Callers` |
| Sagas | A message for a saga of `SubscribeSagas` is checked against the `[Access]` of its contract. A `SagaHost` created by hand checks nothing |

## Limits and non-goals

- The consumer host takes the tenant of its `Workload` caller from the message envelope and does not check it against an allowed scope. On a plaintext message, whoever can write to the broker chooses it. See [Consumer and inbox](/guide/messaging/consumer-and-inbox).
- No decision cache: the policy is evaluated on every protected dispatch.
- Not built: privilege elevation, MCP tools as callers, device ingress.

## Operations

A denied dispatch is recorded in `sinew.dispatch.duration` with `sinew.outcome` = `denied`. `sinew.access.denied` counts denials by route and reason, those of the HTTP adapter included. Alert on a rise. See the [metrics reference](/reference/metrics).

## Compare and choose

Use `[Access]` with a policy for who may call a route, and a resource authorizer for which record they may touch. Plain ASP.NET Core `[Authorize]` suffices only for endpoints that do not dispatch.

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [Entra app-only callers](/guide/security/entra-app-only)
- [HTTP endpoints](/guide/http)
- [Caller identity and access design](/design/caller-identity-and-access)
- [Threat model](/design/security)
