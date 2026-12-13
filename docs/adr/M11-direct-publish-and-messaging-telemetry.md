---
title: "M11: Direct publish, messaging telemetry and Entra app-only callers"
description: Decision on direct publish, messaging span and log tags, trace-context property names and Entra app-only callers.
type: design
area: messaging
verified: 0e051d9
---

# M11: Direct publish, messaging telemetry and Entra app-only callers

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: unit tests with simulated claims and the in-memory transport. Not verified: a real broker, a real Entra token. Not built: tenant, app-role and issuer checks in the Entra option, batching and retry for a direct publish.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. The limits of the Entra option are accepted as documented below · **Roadmap:** item 1.9 and the cheap part of 0.7 in `docs/engineering/roadmap.md` (SG-12 to SG-14 of `docs/engineering/interop-adoption.md`) · **Scope:** `Sinew.Messaging` (direct publisher, trace-context profile, activities, telemetry, event delivery), `Sinew.AspNetCore` (Entra option), the guide pages [direct publish](/guide/messaging/direct-publish), [messaging telemetry](/guide/messaging/telemetry) and [Entra app-only callers](/guide/security/entra-app-only)

## Context

Three requests from the adoption brief, each small and each touching a public type that freezes at 1.0.

1. **SG-12.** `PublishAsync` stages in the outbox or throws. A service with no transaction, such as a function that answers a request and tells another system, has nothing to stage into and wants "send and return when the broker accepts".
2. **SG-13.** Dispatch telemetry exists, and the messaging spans exist (roadmap 0.7), but they lack the identifiers an operator searches by, the trace context travels under a fixed name, and a handler's logs carry no correlation.
3. **SG-14.** The HTTP adapter maps a token to a caller from `sub`, `idtyp` and a client claim. An Entra app-only token has `sub` and often no `idtyp`, so it becomes a user.

## Invariants

1. **A direct publish returns only after the transport accepted the message, or throws.** It never returns early and never swallows a send failure.
2. **A direct publish keeps nothing.** No row, no retry. The caller owns the retry, and the docs say what that costs.
3. **The wire profile of the route applies, and the same check that protects staging protects a direct publish.** A message the profile cannot write is refused before any send.
4. **The outbox keeps the envelope in Sinew's own form.** A choice about wire names (the trace context property) never changes what is stored.
5. **Fail closed.** An app-only token that is not on the allowlist has no caller, so the route denies it. Report-only is the one place a denied token passes, and it is an explicit mode that logs and counts every pass.
6. **No identifier in a metric tag.** Message, correlation and business key values go on spans and, for the first two, in log scopes. Metric tags stay low cardinality.

## Decisions

### 1. Direct publish is a separate publisher, with a per-route switch

| # | Option | Verdict |
|---|---|---|
| A | A flag on `PublishAsync` (`PublishOptions.Direct`) | Rejected. `IIntegrationEventPublisher.PublishAsync(evt, ct)` has no options parameter, and adding one changes the dispatcher's surface for a messaging feature. |
| B | **`IDirectPublisher.PublishAsync` for a call, and `SinewMessagingBuilder.PublishDirect(destination)` to make `PublishAsync` use it for a route** | **Chosen.** "Per-route or per-call" in the brief. The per-call interface carries `StageOptions`, so the message ID, correlation and tenant work as for staging. The per-route switch needs no change at call sites. |
| C | A separate `Sinew.Messaging.Direct` package | Rejected. It needs the serializer, profiles and sender cache that already live in `Sinew.Messaging`, and nothing in it needs a new dependency. |

The call serialises with the same `MessageSerializer`, applies `WireProfiles.For(destination)`, builds the same `OutgoingEnvelope` the relay builds (one shared helper), and sends a batch of one on a cached sender per destination. Encryption happens in the serializer, so it applies.

Decisions inside it:

- **A delayed message is refused**, not held. Nothing could hold it, and sending it at once would break the caller's intent. The message points to `IMessageScheduler`.
- **The exception is the transport's own**, not wrapped. A wrapper would hide `SendBatchException` and the broker's type from callers that already handle them. `SendBatchException` for a batch of one reaches the caller as thrown.
- **A cancelled call is not counted** as sent or failed: the outcome is unknown.
- **The tenant of the current caller is copied** unless `StageOptions.Tenant` sets one, matching `PublishAsync`. The user identity is not copied, for the reason `PublishAsync` already records.
- **One counter**, `sinew.direct.publish`, tagged with the destination and `sinew.outcome` (`sent`, `failed`). It is separate from `sinew.outbox.publish`, whose meaning is "counted at staging".

What this gives up: no atomicity with a database write, no retry, no per-key order across processes, and no batching. The guide page states each one.

### 2. Span tags: add identifiers to spans only

The `create`, new `publish` and `process` spans carry the message ID, the correlation ID as `messaging.message.conversation_id` (the OpenTelemetry messaging convention for it), the business key and `sinew.producer`. The delivery count was already `sinew.attempt` and keeps its name: renaming a tag that exists in docs for no convention gain would break dashboards.

The business key value is whatever the application chose. A key that is personal data then reaches the trace backend. The page says so, and the log scope leaves the key out.

`sinew.producer` is the envelope source on the producing side and the producer the wire profile read on the consuming side. A plain-properties profile writes `ProducerName`, which the producing service's own span does not show, because the profile interface has no way to report it. Fixing that means adding to `IWireProfile`, which is a public contract. Not done.

### 3. The trace context property: a wrapper around the profile, not a profile option

| # | Option | Verdict |
|---|---|---|
| A | A `TraceParentProperty` on `PlainPropertiesOptions` | Rejected. CloudEvents routes and custom profiles would not get it, and the brief asks that it work with wire profiles. |
| B | Store the context under the configured name in the envelope | Rejected. Rows already staged keep the old name, so a rename would strand them or need a migration. |
| C | **A decorator (`TraceContextProfile`) around each route's profile, set by `ConfigureTraceContext`** | **Chosen.** It renames `traceparent` and `tracestate` in the profile's output on write and moves them back to the standard names on read. The stored envelope is unchanged (invariant 4). |
| D | Write the context under both names | Rejected. It adds a property the partner did not ask for, and hides a misconfiguration. |

Consequences handled in the code:

- The relay span used to find the staged context in the wire headers, which are now renamed. It reads it from the stored envelope.
- The consumer span reads the raw headers first and then the envelope's propagated headers, where the decorator puts the context it found. `MessageConsumer` is unchanged.
- A message that already writes the chosen name (a business key with that name, a caller header with that name) is refused by `Validate`, found by writing the message once at staging. Otherwise the relay would overwrite one value with the other and no one would notice.
- The names apply to every route; the wrapper also wraps the default profile. A route cannot undo it.

### 4. Correlation in the log scope: open it in `EventDelivery`

The scope has to surround application code, which the consumer host starts in `EventDelivery`. Putting it there left `MessageConsumer` untouched (another stream is changing it), at the cost that a handler registered directly on a `MessageConsumer` has no scope. The keys are `MessageId`, `CorrelationId` and `Consumer`. A direct publish opens a scope with the first two around its send. The business key is not in the scope, because a log outlives a trace and is read more widely.

### 5. Relay gauges: only what the relay already knows

Three observable gauges read `RelayStatus`, which the health check uses: leases held, shards backing off, and seconds since the last completed cycle. Backlog and oldest-age gauges need a store query (a new member on `IMessageStore` and a change in every store). Consumer gauges need a change in `MessageConsumer`. Both are listed as remaining.

### 6. Entra app-only callers: claims only, with a report-only mode

| # | Option | Verdict |
|---|---|---|
| A | Extend `HttpCaller` rules in place (treat any token without `scp` as a service) | Rejected. It changes every adopter's mapping with no allowlist. The allowlist is the control the brief asks for. |
| B | **An opt-in policy: no `scp`, `idtyp` absent or `app`, and `azp` or `appid` on an allowlist** | **Chosen.** Opt-in, so no existing behaviour changes. Reads claims only, so no new package. |
| C | An authorization policy on each route | Rejected as the only mechanism. The policy runs after the caller is built, and a token with `sub` has already become a user. |

Decisions inside it:

- **Denial is "no caller"**, so the route answers 403 through the existing path. The handler never runs.
- **No application claim means the token is not app-only.** An Entra access token always has `azp` or `appid`, so a token without either is not one: it is an ID token or another issuer's token, and it keeps the ordinary mapping. The first version denied it (`no_client_id`), and that denied every user who signed in through a cookie in an app that also took bearer tokens, because the ID token of a user has no `scp`, `idtyp` or client claim. Amended 2026-12-13.
- **`scp` also under its mapped name**, because the JWT bearer handler renames the claim unless told not to.
- **Report-only lets the call through as a service caller** named by the application ID. Every pass is logged at warning level and counted (`sinew.entra.app_only.denied`, `sinew.mode` = `report_only`).
- **An empty allowlist is refused unless report-only is on.** Enforcing an empty list denies every app-only caller, which is a misconfiguration to catch at startup. Report-only with an empty list is the first rollout step.
- **The metric has no application tag.** The application ID goes in the log.

What it does not check, stated on the page: signature, issuer, audience and expiry (the JWT bearer handler's job), the tenant, and app roles.

## Consequences

- Three new public types and three new methods, listed in the `PublicAPI.Unshipped.txt` files: `IDirectPublisher`, `TraceContextOptions`, `EntraAppOnlyOptions`, `SinewMessagingBuilder.PublishDirect`, `SinewMessagingBuilder.ConfigureTraceContext`, `AddSinewEntraAppOnly`.
- Every route's profile is wrapped when the trace context names change, so a stack trace through a profile has one more frame, and `WireProfiles.For(...)` no longer returns the instance the caller registered. Nothing in the repository compared them.
- The relay span's links now come from the stored envelope, not from the wire headers.
- The `create` and `process` spans carry four more tags each.
- The Sinew.Interop test project references `Microsoft.Extensions.DependencyInjection` (MIT) to build a container.

## Verification and what is not verified

Tests were written first and seen to fail (a compile failure for a new member, then assertions). In memory, on `net10.0` and `net11.0`: direct publish (send, failure, profile, delay, cancellation, tenant, route mode, startup check, counters), the tags on the three spans, the configured property end to end (relay, consumer, link, direct, stored form, trace state, collisions, registration), the log scopes, the relay gauges, and the Entra mapping (unit and through HTTP, including report-only and user tokens).

Not verified: any real broker (Service Bus carries `Diagnostic-Id` in practice, which was not checked), a real Entra token or tenant, `tid` and `roles` handling (documented as not covered), Native AOT and trimming of the new code (no reflection was added; no publish was run), and the cost of any of it. No benchmark was run.

## Revisit when

- A partner needs `baggage`, or a different property name on one route.
- An operator needs a count of waiting messages: add a store query and the backlog gauges.
- `IWireProfile` is next changed: let a profile report its producer name, so the producing span can show it.
- A real Entra deployment shows that the tenant or the roles must be part of the allowlist.

## Risks accepted and how each is mitigated

Accepted on 2026-12-07. 
| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| The Entra option treats any token without `scp` as app-only and checks no tenant, roles, issuer or audience | The option is opt-in and fails closed: an empty allowlist is refused, a token with neither `azp` nor `appid` is denied, and `idtyp` other than `app` is not app-only. Issuer, audience and tenant are what the ASP.NET Core JWT validation already enforces before the principal exists, so repeating them here would add a second copy that can drift. The guide says it is safe only where Entra is the sole issuer and says to use a route policy for roles | An app with several issuers must add its own policy. Tenant and role checks may follow |
| Report-only passes unlisted apps | Report-only is a rollout aid. It logs and counts every would-be denial (`sinew.entra.app_only.denied`) so the allowlist can be filled from real traffic before enforcing. The guide says the allowlist protects nothing while it is on | A deployment left in report-only is unprotected. Alert on the counter staying non-zero in production |
| Without the option, an app-only token with a subject and no `idtyp` maps to a user | A test records this behaviour so any change is deliberate. The option is the fix for adopters who need it. The gap predates this work | Adopters who skip the option keep the old mapping |
| Business key values on spans can expose personal data | Only identifiers go on spans, never on metric tags. The guide tells users to use opaque keys, and the business key is kept out of log scopes | The framework cannot know whether a key is personal. The contract owner decides |
| Direct publish has no atomicity, retry or cross-process order, and a retry may duplicate | It is a separate `IDirectPublisher` plus a per-route switch, so nobody gets it by accident. A delayed message is refused. The transport's exception is thrown unwrapped so the caller sees the failure and decides. The docs state it gives no atomicity | Callers that need atomicity must use the outbox |
