---
title: "M16: Quarantine operator endpoints and the sinew quarantine commands"
description: Decision on how an operator lists, replays and discards quarantined messages from a terminal without the tool ever running the service's code.
type: design
area: operations
verified: 8e73fa3
---

# M16: Quarantine operator endpoints and the `sinew quarantine` commands

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the real endpoints and the real CLI in one process (in-memory store, in-memory transport, test server), and the CLI against a stand-in server. Also verified: a Native AOT publish of `samples/ShopApi` that maps and calls the endpoints (Windows, no warnings), and the Aspire inventory service on PostgreSQL and Azurite. Not verified: a deployed service behind a real identity provider, the Linux AOT job in CI. Not built: fingerprints and grouping, replay rate limits, per-tenant operator scoping, bulk replay.
:::

**Status:** Accepted by the product owner on 2026-12-09; implemented · **Roadmap:** 1.0 (the quarantine CLI named in the plan) · **Scope:** `Sinew.AspNetCore` (`MapSinewQuarantine`), `Sinew.Tool` (`quarantine`), the guide pages [Quarantine](/guide/durability/quarantine) and [Diagnostics](/guide/diagnostics)

## Context

`QuarantineService` can replay a message only inside the service: replay runs the stored message through the consumer's own handlers, wire profile, allowlist and dedupe. The `sinew` tool reads assembly metadata and never runs application code, by design. A command line that replays therefore cannot open the database and call the service itself. Until now each adopter hand-wrote admin endpoints, as the Aspire sample did.

## Invariants

1. **The tool never runs the service's code and never reads its store.** Replay happens in the service.
2. **The endpoints cannot be mapped without an authorization policy.** There is no open default.
3. **Who resolved a record comes from the caller's token**, never from a request field. A caller with no subject cannot replay or discard.
4. **The credential never travels on the command line**, and never over cleartext http to another machine.
5. **The tool never prints a payload.** The list and read responses have no payload or envelope.
6. **Additive public API only.** The 1.0.0-rc.1 baseline holds.

## Decisions

### 1. The tool calls endpoints the service maps

| Option | For | Against |
|---|---|---|
| **A. Admin endpoints in `Sinew.AspNetCore`, a client in the tool (chosen)** | Replay stays in the service; the service's own authentication decides who may call; the actor is the verified `sub`; adopters stop hand-writing the same four endpoints | The service must be reachable from the operator; one more public API |
| B. The tool opens the store and replays | No endpoint to expose | Needs the service's handlers, wire profile and connection string in the tool; runs application code, which breaks invariant 1; no authentication of the operator |
| C. A separate admin process | Isolated | A second deployable that must reference every consumer's handlers; no gain over A |

### 2. Shape of the endpoints

`MapSinewQuarantine(policy, pattern = "/sinew/quarantine")` returns the route group, so the adopter can add filters or metadata. Four endpoints: list, read, replay, discard. They use `RequestDelegate` handlers and a source-generated JSON context, so they are written to be safe for Native AOT and trimming. Replay answers 200 for `Handled` and `StillFailing`, 404 for `NotFound` and 409 for `NotActive`, `UnknownConsumer` and `Unreadable`, with the outcome name in the body. A 404 for a record carries a problem body; a bare 404 means the URL is wrong. That lets the tool tell "no such record" (exit 1) from "this is not the quarantine endpoint" (exit 2).

List returns 12 fields per record and never the payload or envelope. Bounds: 1000 records per call, a note of 1000 characters, a request body of 8 KiB.

### 3. The actor

The actor is the `sub` claim, then the name identifier. Without one, replay and discard answer 403 and nothing changes; list and read still work. The alternative, a free-text actor field, would make the audit trail whatever the caller typed.

### 4. The credential

Bearer token from `SINEW_TOKEN` or the variable `--token-env` names. There is no `--token` option: it is refused with an explanation. The tool refuses a token over `http` unless the host is loopback, and does not follow redirects, so a sign-in redirect is reported and the token does not follow it.

### 5. Exit codes

0 done; 1 the operation ran and did not succeed (still failing, not found, not active, unknown consumer, unreadable); 2 the tool could not do it (arguments, network, 401, 403, 400, 5xx, wrong URL, a response it cannot read, an outcome it does not know). Scripts can retry on 1 after fixing the cause and alert on 2.

## Consequences

- `sinew quarantine` works against any service that maps the endpoints, whatever transport or store it uses.
- The Aspire sample's hand-written endpoints are replaced by one line.
- An operator who passes the policy sees every tenant's records. Per-tenant scoping is not built; the guide says so.
- The two halves are written apart. `QuarantineEndToEndTests` runs the real tool against the real endpoints, so a change to either side that breaks the contract fails a test.

## Risks

| Risk | Mitigation | Residual |
|---|---|---|
| An adopter maps the endpoints with a weak policy | The policy name is required and has no default; the guide says what the policy must check | A policy that admits everyone is the adopter's choice |
| The response gains an outcome this tool does not know | The tool exits 2 and names it | Upgrade the tool |
| A token leaks through the logs of a proxy | Header only, never in the URL | Proxy configuration is the adopter's |

## Revisit when

An adopter needs per-tenant operators, bulk replay, or a rate limit on replay. Each is additive to the endpoints.
