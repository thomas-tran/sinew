---
title: Security model
description: The Sinew security model, covering caller kinds, internal-by-default routes, the access guard and resource authorizers, rejection of unknown contracts, and message-body encryption.
type: concept
area: security
verified: 5457b84
---

# Security model

::: info Status
Built. Tested on .NET 10 and .NET 11: caller kinds, the access guard, `[Access]`, the ASP.NET Core policy evaluator, resource authorizers, Entra app-only callers, rejection of unknown contracts, AES-256-GCM message-body encryption, `[Encrypted]`, `[PersonalData]` and analyzer SNW0601, the Azure Key Vault key provider, and the route manifest check. Verified against: unit tests with a test authentication handler and simulated claims, PostgreSQL 17.6 (searching stored bytes for plaintext) and a fake key client. Not verified: a real identity provider, a real Entra token, any real Key Vault, a dedicated cryptography review. One outside security review was done in December 2026; it was not a dedicated cryptography review. Not built: signed envelopes, the audit sink, `AsSystem` and `ForTenant`, the access decision cache, the MCP and IoT adapters, redaction of `[PersonalData]` properties, AWS and Google Cloud key providers, the manifest startup check. Decision records: [ADR M6](/adr/M6-message-encryption), [ADR M9](/adr/M9-azure-key-vault-key-provider), [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry).
:::

The security model is the set of rules about who may call what, what a receiver trusts, and what is encrypted. You need it before you expose a route or send a message that holds personal data.

## Definition

A **caller context** is the identity of whoever makes a call: kind, user or service ID, tenant, deadline and claims, set by an entry adapter. An **access guard** checks it against the route's declared access before any user code runs. A **resource authorizer** is a per-message class that checks data-dependent ownership. **Message-body encryption** encrypts a message's payload with AES-256-GCM. See the [glossary](/reference/glossary).

## Context

Without a model, anything that can reach a dispatcher can call any handler, and any payload can pick the type it is parsed as. Sinew makes exposure explicit: a route is internal until you bind it, identity comes only from an entry adapter, and a receiver parses only registered contracts. It builds on ASP.NET Core authentication and authorization; Sinew does not issue tokens or define a policy language.

## Concepts

### Caller kinds

`CallerKind` has six values: `User`, `Service`, `Workload`, `System`, `Agent` and `Device`. The ASP.NET Core binding produces `User` and `Service` callers, and `UseSinewCaller()` gives controllers and hand-written endpoints the same ones. `CallerContext.System(reason)` produces a `System` caller for jobs. The consumer host runs handlers with a `Workload` caller. `Agent` and `Device` kinds exist, and `TestCaller` can make them, but no built adapter sets them.

### Access levels

| Level | How you get it | Who may call |
|---|---|---|
| Internal | A message without `[Access]` | Any dispatch with an established caller, whatever its kind |
| Protected | A message with `[Access]` | Callers whose kind is in `Callers` (default `User`, `Service`, `Workload`) who satisfy `Policy` when set |

### Resource authorization

A policy decides whether a kind of caller may call a route. A resource authorizer decides whether this caller may touch this record. It returns `Allow`, `Deny` or `NotFound`; use `NotFound` so the answer does not reveal that another customer's order exists.

### Contracts as an allowlist

A receiver resolves a type from the registered contracts by name and version. A payload cannot select a type.

### Encryption

A contract whose type is marked `[Encrypted]`, or that is registered with `encrypt: true`, has its payload encrypted with AES-256-GCM. The key ID, algorithm and scheme version are in the envelope. The associated data binds the key ID, algorithm, message ID, contract name and version, tenant and, from scheme version 2, the message expiry, so a ciphertext cannot be moved to another message or tenant and its expiry cannot be changed. Senders write version 2 and receivers read versions 1 and 2; a version 1 message keeps its expiry unbound, and a build from before the change refuses version 2 as `InvalidEnvelope`, so upgrade receivers first. Message ID, contract, tenant, ordering key and correlation IDs stay readable.

## How it works

For each dispatch the guard checks in this order and stops at the first failure (the order of all pipeline stages is on [middleware](/guide/handlers/middleware#the-pipeline)):

1. The call is not nested too deep and the caller deadline has not passed.
2. A caller context is set, else denied with `no-caller-context`. This holds on internal routes too.
3. An internal route is allowed.
4. The caller kind is in `Callers`, else `caller-kind-not-allowed`.
5. When `Policy` is set, an `IAccessPolicyEvaluator` must be registered, else `no-policy-evaluator`. A missing evaluator never allows.
6. The policy allows the caller, else `policy-denied`. The ASP.NET Core evaluator also denies, with the same code, when the policy throws or does not exist, and logs the exception as event 100.
7. After validation, the route's resource authorizer runs.

On the message path, the receiver checks the envelope before any handler runs and rejects an unknown contract, an oversize payload, a wrong content type, an expired message or an undecodable one. For an encrypted contract it also rejects a missing key, an unknown key and a failed decryption. No existing diagram shows the guard; the numbered steps are the flow.

| Caller kind | Set by | Typical use |
|---|---|---|
| `User` | ASP.NET Core binding, `UseSinewCaller()` | A signed-in shopper |
| `Service` | ASP.NET Core binding, `UseSinewCaller()`, Entra app-only option | Another application calling your API |
| `Workload` | Consumer host | A handler running a received message |
| `System` | `CreateSystemScope(reason)`, or `CallerContext.System(reason)` in a scope of your own | A job, a background service or start-up code |
| `Agent`, `Device` | No built adapter | Reserved |

## Using it

Write an ownership check as a resource authorizer; the generator finds it, so nothing is registered:

<<< @/../samples/DocSamples/Validation.cs#resource-authorizer{csharp}

Mark a message `[Encrypted]` and register a key provider:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#encrypted-contract{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#register-encryption{csharp}

Mark a route's callers and policy with `[Access(Policy = "...", Callers = ...)]`; examples are in the [access guide](/guide/security/access) and [HTTP guide](/guide/http).

## Configuration

| Option | Default | Effect |
|---|---|---|
| `[Access].Callers` | `User`, `Service`, `Workload` | Caller kinds allowed |
| `[Access].Policy` | none | ASP.NET Core policy name |
| `[Encrypted]` on the message type | not encrypted | Encrypt the payload on every registration of the type; needs a key provider at registration |
| `AddContract<T>(..., encrypt: true)` | false | The same for one registration; `false` does not switch `[Encrypted]` off |
| `MessageSerializerOptions.MaxPayloadBytes` | 1 MiB | Larger payloads are rejected |
| `EntraAppOnlyOptions.AllowedApplications`, `ReportOnly` | none, false | Allowed client IDs; log and count without denying |
| `KeyVaultKeyProviderOptions` cache lifetime, capacity, timeout | 15 min (at most 24 h), 64 (at most 4096), 30 s | Key Vault data-key cache |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| No caller in scope | Denies | Handler not called | `no-caller-context` | Set the caller in the entry adapter |
| Policy store fails | Denies, fails closed | No access by accident | `policy-denied`, and log event 100 from the ASP.NET Core evaluator | Fix the policy source |
| Unknown contract or size or type | Rejects before any handler | No untrusted parse | `sinew.quarantine.added` by reason | Register the contract or fix the producer |
| Key provider outage while staging | The send fails; nothing is staged unencrypted | No plaintext sent | An exception in the publisher | Restore the provider |
| Key provider outage while consuming | The message is redelivered | Not lost | Consumer retries | Restore the provider |
| Unknown or altered key | Rejects `UnknownKey` or `DecryptFailed` | Not handled | Quarantine reason | Check key IDs and rotation |
| Entra token not on the allow list | Denies, or in report-only mode logs and counts | No service caller | `sinew.entra.app_only.denied` | Add the client ID |

## Security considerations

Read identity from `ICallerContext`, never from a message body or header. Do not put names or card numbers in the tenant, ordering key, business key or headers: they are not encrypted. A resource authorizer must return `NotFound` for another user's record. Policies run with no resource, so keep ownership checks out of policy handlers. Quarantine holds raw payloads and `QuarantineService` checks no caller, so protect it. An outage of an encryption key provider stops sends of encrypted messages. Sinew supplies the control; it does not certify compliance and does not hold your keys. `CallerContext.Entry` and `Reason` are stored for later audit and nothing reads them yet.

## Limits and non-goals

Not built: audited elevation (`AsSystem`, `ForTenant`), the audit sink, signed envelopes, the access decision cache, MCP and IoT callers, redaction of `[PersonalData]` properties (the attribute is only a label), AWS and Google Cloud key providers, per-tenant key catalogs and crypto-shredding workflows, and analyzers SNW0101 and SNW0103. A replay of an idempotent HTTP request runs the route's access steps again before it returns the stored response. Internal routes trust any in-process caller with an established context, which is an open sign-off item in the design. Not verified: a dedicated cryptography review, FIPS mode.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.quarantine.added` (`sinew.reason`) | Messages rejected for contract, size or key reasons |
| Counter | `sinew.entra.app_only.denied` (`sinew.mode`, `sinew.reason`) | App-only tokens denied or that would be |
| Counter | `sinew.keyvault.calls`, `sinew.keyvault.cache.hits` | Key Vault calls and cache hits |
| Metric | `sinew.dispatch.duration` outcome `denied` | Access denials |

There is no access-denied metric of its own. Alert on a rise of `denied` outcomes and on any `DecryptFailed` or `UnknownKey` quarantine reason. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| Who may call a route | `[Access]` with callers and a policy |
| Who may touch this record | A resource authorizer |
| Keep a payload private on the broker | `[Encrypted]` or `encrypt: true`, and a key provider |
| Keys wrapped by a managed vault | The Azure Key Vault provider |
| Allow only named applications | The Entra app-only option |
| Isolate tenants hard | A separate service and database; see [multi-tenancy](/concepts/multi-tenancy) |

## Related

- [Access guide](/guide/security/access), [encryption](/guide/security/encryption), [Key Vault](/guide/security/key-vault), [Entra app-only](/guide/security/entra-app-only), [manifest](/guide/security/manifest)
- [Security design](/design/security), [caller identity and access design](/design/caller-identity-and-access)
- [ADR M6](/adr/M6-message-encryption), [ADR M9](/adr/M9-azure-key-vault-key-provider)

## Next steps

You have reached the end of the concept path. Continue with the [tutorials](/tutorials/), starting at [your first handler](/introduction/getting-started), or go back to the [concept map](/concepts/).
