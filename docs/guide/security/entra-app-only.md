---
title: Entra app-only callers
description: Map Microsoft Entra app-only tokens to service callers with an allowlist and a report-only rollout.
type: guide
area: security
verified: develop af13b92
---

# Entra app-only callers

A service that calls yours with a Microsoft Entra app-only token (client credentials, no signed-in user) should arrive as a service caller named by its application ID. This page describes the option that does that for `Sinew.AspNetCore` routes, and its report-only mode for rolling an allowlist out without breaking callers.

::: info Status
Built and tested with simulated claims (a test authentication handler that sets claims from a header) on `net10.0` and `net11.0`. It was not run against a real Entra tenant, and no real token was parsed. Decisions: [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry), Accepted.
:::

## Why the default mapping is not enough

Without this option, `Sinew.AspNetCore` treats a token with a subject as a user, unless it has the `idtyp = app` claim. Entra puts `sub` (the service principal) on an app-only token, and `idtyp` is an optional claim that the app registration has to be configured to emit. So an app-only token without `idtyp` becomes a `User` caller whose user ID is a service principal, and a route that allows only services denies it, while one that allows users lets it in as a person.

## Turn it on

Add the application IDs that may call. The route has to allow the `Service` caller kind.

<<< @/../samples/DocSamples/EntraAppOnly.cs#service-route{csharp}

<<< @/../samples/DocSamples/EntraAppOnly.cs#entra-allowlist{csharp}

The rule:

| Token | Result |
|---|---|
| No `scp` claim, and `azp` or `appid` is on the allowlist (case is ignored) | A `Service` caller. `ServiceId` is the application ID, and `UserId` is empty |
| No `scp` claim, and no application on the allowlist | Denied: no caller, so the route answers 403. Counted and logged |
| An `scp` claim, or `idtyp` that is not `app` | Not app-only. The ordinary mapping applies, so a signed-in user stays a user |
| Neither `azp` nor `appid` | Not app-only. Every Entra access token has one of them, so a token without either is not an access token, such as the ID token of a user who signed in through a cookie. The ordinary mapping applies |

`scp` is also recognised under the name the JWT bearer handler gives it when it maps claims (`http://schemas.microsoft.com/identity/claims/scope`). The option reads claims from the principal that ASP.NET Core authentication built. It adds no package.

## Roll out with report-only

An allowlist that is wrong breaks a caller. Report-only mode shows who would be denied, and lets the call through.

<<< @/../samples/DocSamples/EntraAppOnly.cs#entra-report-only{csharp}

In report-only mode, each app-only token from an application that is not on the list:

- is logged as a warning that names the application ID and the route, and says it would be denied;
- is counted in `sinew.entra.app_only.denied` with `sinew.mode` = `report_only`;
- is let through as a `Service` caller named by the application ID.

Read the log and the counter for a period, add the applications you recognise, and turn report-only off. Enforcing mode counts the same denials with `sinew.mode` = `enforced`. While report-only is on, the allowlist protects nothing. An empty allowlist is refused unless report-only is on, because it would deny every app-only caller.

The counter carries only the mode and the reason. The application ID is in the log, not in a metric tag.

## What this does not check

- **Signature, issuer, audience and expiry.** JWT bearer authentication does those before a request reaches Sinew. If it is configured to accept any issuer or any audience, this option cannot tell.
- **The tenant.** An application is identified by its ID. A multi-tenant application that another tenant runs, with the same application ID, is accepted if the ID is on the list. If that matters, also check the `tid` claim in an authorization policy on the route.
- **App roles.** Entra puts the roles a caller was granted in a `roles` claim. This option does not look at them, so any allowlisted application passes. Use a policy on the route (`RequireClaim("roles", "...")`) to restrict it further.
- **Other issuers.** The option treats a token without `scp` that has an `azp` or `appid` claim as app-only, which is true for Entra. Another issuer's user token that has neither claim keeps the ordinary mapping, but one that has an `azp` claim and no `scp` would be treated as app-only. Use it where Entra is the only issuer of the routes.

## An app that also signs users in

An app that signs users in with Entra through a cookie (OpenID Connect) and also accepts bearer tokens has both kinds of principal on the same routes. The ID token behind the cookie has no `scp`, no `idtyp`, and no `azp` or `appid`, so it is not app-only and the signed-in user stays a `User` caller. Before this rule, such a user was denied as if they were an application.

## Failure behaviour

| Situation | Result |
|---|---|
| Option not registered | No change from the default mapping |
| Registered twice | `InvalidOperationException` at registration |
| Empty allowlist without report-only | `InvalidOperationException` at registration |
| A blank allowlist entry | `ArgumentException` at registration |

## Related

- [HTTP endpoints](/guide/http)
- [Access and caller identity](/guide/security/access)
- [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry)
