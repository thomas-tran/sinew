---
title: Access policy and caller identity
description: How the access guard decides who may call a route, what a caller context is, and how resource authorizers and denials behave.
type: concept
area: security
verified: develop af13b92
---

# Access policy and caller identity

::: info Status
Built and tested on net10.0 and net11.0 (`Sinew`, `Sinew.Abstractions`, `Sinew.AspNetCore`). Verified against: unit and integration tests with a test authentication handler. Not verified: a real identity provider, tokens from non-Entra providers, and the consumer host's caller identity under a real broker. Not built, and therefore not described as features here: `AsSystem` and `ForTenant` elevation, an access decision cache, a manifest enforcement option, MCP and device entry adapters, and build checks that stop an internal route from being bound.
:::

Every route has an access level, and the dispatcher enforces it for every dispatch, whichever way the call arrives. A route is internal until you mark its message with `[Access]`. The guard needs a caller context for every dispatch and fails closed when anything is missing.

## Definition

An **access guard** is the first check of the dispatch pipeline after admission. A **caller context** is the identity of whoever is making a call (kind, user or service ID, tenant, deadline, claims), set by the entry adapter before dispatch. A **resource authorizer** is an optional per-message class that decides whether this caller may use this record. See the [glossary](/reference/glossary).

## Context

The guard sits before validation. Without it, anything that can reach a dispatcher could call any handler. With it, the rule for each route is written next to the message and is visible in the [route manifest](/guide/security/manifest).

## Concepts

### Caller kind

`CallerKind` has the values `User`, `Service`, `Workload`, `System`, `Agent` and `Device`. `CallerKinds` is the matching flags enum used in `[Access]`. The ASP.NET Core binding produces `User` and `Service` callers, and `CallerContext.System(reason)` produces a `System` caller. No built entry adapter sets `Workload`, `Agent` or `Device`; code and `TestCaller` can create them.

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

For each dispatch the guard checks in this order and stops at the first failure.

1. The nesting depth is below `SinewOptions.MaxNestingDepth`.
2. The caller's deadline, if any, has not passed.
3. A caller context is set. Without one the dispatch is denied with the code `no-caller-context`.
4. An internal route is allowed here.
5. The caller kind is in `Callers`, else denied with `caller-kind-not-allowed`.
6. When `Policy` is set, an `IAccessPolicyEvaluator` is registered, else denied with `no-policy-evaluator`. A missing evaluator never allows.
7. The evaluator allows the policy, else denied with `policy-denied`. `Sinew.AspNetCore` registers an evaluator over `IAuthorizationService`; it rebuilds the principal from the caller's claims and denies when the policy store fails or the policy name is unknown.
8. After validation, the route's `IResourceAuthorizer<TMessage>` runs, if one exists.

Nested dispatch from a handler uses the same caller context.

## Using it

Mark the message with `[Access(Policy = "...", Callers = ...)]`, register the policy with `AddAuthorizationBuilder().AddPolicy(...)`, and call `AddSinewAspNetCore()` so the evaluator exists. Compiled examples are in `samples/ShopApi` and on the [HTTP endpoints](/guide/http) page.

A background job that dispatches must set a caller first: create a scope, then call `ICallerContextAccessor.Set(CallerContext.System("reason"))`. A dispatch without one is denied.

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
| Default | Routes are internal until `[Access]`. An internal route still needs a caller context but accepts any kind, so do not expose one through a binding you do not control |
| Widening | Adding a caller kind or removing a policy widens access. Catch it with `sinew manifest check` in CI |
| Tenant | The tenant is part of the caller context; see [multi-tenancy](/guide/multi-tenancy) |
| Logging | The denial code and route are logged; the policy expression is not |

## Limits and non-goals

- Whether the consumer host sets a caller for message routes is not verified on this page; see [Consumer and inbox](/guide/messaging/consumer-and-inbox).
- No decision cache: the policy is evaluated on every protected dispatch.
- Not built: privilege elevation, MCP tools as callers, device ingress.

## Operations

A denied dispatch is recorded in `sinew.dispatch.duration` with `sinew.outcome` = `denied`; there is no separate access metric. See the [metrics reference](/reference/metrics).

## Compare and choose

Use `[Access]` with a policy for who may call a route, and a resource authorizer for which record they may touch. Plain ASP.NET Core `[Authorize]` suffices only for endpoints that do not dispatch.

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [Entra app-only callers](/guide/security/entra-app-only)
- [HTTP endpoints](/guide/http)
- [Caller identity and access design](/design/caller-identity-and-access)
- [Threat model](/design/security)
