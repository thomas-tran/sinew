---
title: "M9: Azure Key Vault key provider"
description: Decision on the Azure Key Vault key provider that wraps message-encryption data keys.
type: design
area: security
verified: 0e051d9
---

# M9: Azure Key Vault key provider

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a fake `CryptographyClient`. Not verified: any real Key Vault, an independent cryptography review. Not built: re-wrapping under a newer key version, per-tenant keys.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. No independent cryptography review. Not run against a real Key Vault · **Roadmap:** Azure stack item 3, version 1.0 plan M4 rc.1 (Key Vault provider), interop requirement SG-15 · **Scope:** `src/Providers/Sinew.Messaging.KeyVault`, `tests/Sinew.Messaging.KeyVault.Tests`, the guide page [Key Vault key provider](/guide/security/key-vault)

## Context

[ADR M6](/adr/M6-message-encryption) put encryption behind `IMessageKeyProvider`: the envelope carries a key ID and the provider turns the ID into a 256-bit key. It built a static provider and a configuration provider, and left the Key Vault provider to the Azure tier "with nothing beyond this interface". This ADR is that provider.

The reason to use Key Vault is custody, not cryptography. The AES-256-GCM work stays in `Sinew.Messaging` and is unchanged. What Key Vault adds: the plaintext data key is never stored anywhere a person or a backup can read it; reading it needs an Entra ID identity with permission on one key; and every unwrap is an event in Key Vault's audit log. Disabling the key version or removing the permission stops the service within the cache lifetime.

Sinew still supplies a control and does not certify compliance. The operator owns the Key Vault key, its access policy, rotation schedule and destruction.

## Invariants

M6's five invariants hold. This provider adds four.

1. **A plaintext data key exists only in the memory of the process that unwrapped it.** It is not logged, not in an exception, not in a metric and not written anywhere. The only persistent form is the wrapped value.
2. **Fail closed.** When Key Vault is unreachable, slow, or refuses a call, the provider throws. It never returns `null` for an ID it knows, a key it could not unwrap, a key past its cache lifetime, or any plaintext fallback. A send fails and a receive is redelivered by the transport.
3. **No secret enters the provider.** It authenticates with `DefaultAzureCredential` only. No public member takes a connection string, client secret, certificate or token.
4. **A wrapped value is sent only to the configured vault and key.** A value that names another host, another key, another algorithm or no version is refused before any call.

## Threat model additions

| Asset | Adversary | In scope |
|---|---|---|
| Data key at rest | Reads configuration, source control, backups, the outbox table, the broker | Yes. The catalog holds ciphertext that only Key Vault can open. It may be committed and stored in ordinary configuration. |
| Data key in transit to the service | Observes traffic to Key Vault | Out of scope here: TLS, handled by the Azure SDK. |
| Wrapped-key catalog integrity | Can write configuration | Partly. The writer cannot make the service call another host (invariant 4) and cannot produce a wrapped key without wrap permission. The writer can delete a wrapped key (messages become `UnknownKey`, quarantined, replayable), and can place one valid wrapped key under another key ID (see "Not bound to the ID" below). |
| Key use audit | The operator, after an incident | Yes, partly. Key Vault records each unwrap. With the cache that is one unwrap per key per instance per cache lifetime, so the log shows when keys were used, not how many messages were read. |
| Service process | Reads memory or a dump | No. Unwrapped keys sit in the cache for up to the lifetime and are not zeroed when evicted (`MessageKey` has no dispose). |
| Availability of Key Vault | Outage, throttling, a revoked permission | No guarantee. The behaviour is defined (invariant 2) and measured by tests against a fake, not against the service. |

## Decisions

### 1. Where wrapped keys live: a catalog in configuration

M6 chose the direct model: a key ID names a 256-bit key, and a provider "can still implement KEK and DEK wrapping behind the key ID". The question here is where the wrapped data key is stored so that every producer and consumer can find it by ID.

| # | Option | Verdict |
|---|---|---|
| A | Wrapped data key in every message | Rejected by M6: 300 to 600 bytes per message, and a change of envelope. |
| B | Use the Key Vault key to encrypt payloads directly | Rejected. One remote call per message, RSA's small plaintext limit, and Key Vault throttling on the hot path. The Azure design page already says Key Vault keys never encrypt payloads directly. |
| C | **A catalog in configuration: `Keys:{id}` holds the wrapped data key, `CurrentKeyId` names the key for new messages** | **Chosen.** Same shape as `ConfigurationMessageKeyProvider`, so any configuration source works (appsettings, environment, Azure App Configuration) and a reload rotates without a restart. A wrapped key is not secret, so it needs no secret store. No new service, no new package, no cross-instance coordination. |
| D | A catalog the library owns in a store (a Key Vault secret, a blob, a database table) | Not built. It needs another Azure package (`Azure.Security.KeyVault.Secrets` or Storage), and two instances that rotate at once need a rule for who wins. Worth building only if operators find configuration unworkable. |
| E | Derive data keys from a Key Vault HMAC or key-derivation call | Not available for standard-tier vault keys. |

The cost of C: creating and distributing a wrapped key is an operator step. `CreateWrappedKeyAsync` makes the key and returns the text to store; nothing in Sinew writes configuration.

### 2. Wrapped value format and algorithm

`sinew-kv1|RSA-OAEP-256|{versioned key URI}|{base64 of the wrapped key}`.

- The versioned key URI records which version of the Key Vault key wrapped this data key. Only that version unwraps it, so the version must travel with the value. It is the `KeyId` the wrap result reports; if the result has no version the provider throws instead of storing a value it could not unwrap after a rotation.
- Parsing is strict. The URI must be `https`, with the same authority and key name (compared ignoring case: Key Vault reports the name as stored) as the configured key and exactly one more segment (the version), and no query or fragment. The algorithm must be `RSA-OAEP-256`. Anything else is refused before any call. Why: the provider's Entra ID token is sent to whichever host the client talks to. A catalog value that could name another host would let someone who can write configuration collect tokens.
- **RSA-OAEP-256 only.** RSA1_5 is excluded (PKCS#1 v1.5 padding). `A256KW` is valid only for Managed HSM symmetric keys, which this work could not test. EC keys cannot wrap. Other algorithms can be added without changing the value format, because the algorithm is in the value.
- The unwrapped result must be exactly 32 bytes. Otherwise the provider throws and names the key ID.
- **One client per key version.** The provider keeps the `CryptographyClient` it builds for a versioned key URI and reuses it for every unwrap with that version, up to 32 versions. The client library is thread safe and meant to be reused, and a client bound to one version never changes. Before 2026-12-13 each unwrap that missed the cache built a new client, which has to read the key from Key Vault again before it can work. Wrapping still builds a new client without a version each time, because that client can hold an old key version after a rotation, and wrapping is a deployment step. Not verified against a real vault: how many calls a new client makes.

### 3. Rotation: two layers

| Layer | What rotates | How | What happens to old |
|---|---|---|---|
| Data key (the key a message is encrypted with) | A new 256-bit key | The operator calls `CreateWrappedKeyAsync`, adds the result as `Keys:{newId}`, then sets `CurrentKeyId`. M6's order applies: consumers first, then producers. | The old ID keeps resolving. |
| Key Vault key (the key that wraps data keys) | A new version of the key in Key Vault | Rotate it in Key Vault (manual or Key Vault's rotation policy). The provider needs no change: the configured URI has no version. | Wrapped keys keep unwrapping with the version recorded in them, so that version must stay enabled. New data keys created after the rotation are wrapped by the new version. |

What this does not do, stated plainly:

- Rotating the Key Vault key does not re-wrap existing data keys, and does not change which data key new messages use. "New key version used for new messages" is true for each data key created after the rotation, and only once the operator makes that data key current. There is no automatic data-key creation.
- A Key Vault key version cannot be retired while any live data key is wrapped by it. There is no re-wrap operation (unwrap with the old version, wrap with the new, replace the value, keep the key ID). It is a natural addition and is not built. Until it exists, the old version stays enabled for as long as messages under data keys it wrapped must stay readable.
- The 2^30 messages per data key rule from M6 is still the operator's to count. Rotating the Key Vault key does not reset it.
- If an old version is disabled or deleted, its data keys fail with the Key Vault status code in the message (403 or 404) and the receiver redelivers. That is visible and recoverable by re-enabling the version in the vault's soft-delete window. It is not reported as `UnknownKey`, which means "never existed or was removed from the catalog".

### 4. The cache

| Setting | Default | Bound | Reason |
|---|---|---|---|
| Lifetime | 15 minutes | more than 0, at most 24 hours | **Absolute**, not sliding: a key in constant use still expires. This is the time between revoking the identity's permission or disabling the key and the service stopping. |
| Capacity | 64 keys | 1 to 4096 | A service holds a handful of keys. When full, entries past their lifetime go first, then the one cached longest ago. |
| Unwrap timeout | 30 seconds | more than 0 | The Azure SDK's own retries can run for minutes. A message path needs a bound. |

Behaviour that is a decision, not an accident:

- **No stale-if-error.** An entry past its lifetime is never served, even if Key Vault is down. Serving it would make revocation depend on Key Vault being healthy. The cost is that an outage longer than the remaining lifetime stops sends and receives that need an uncached key.
- **Concurrent requests for one key share one Key Vault call.** The call has its own timeout and is not cancelled when a caller cancels; the cancelling caller returns at once and the others still get the key.
- **The cache entry is tied to the exact catalog value.** Replacing a wrapped key under the same ID reads again; removing it makes the ID unknown at once, even while cached.
- **Failures are not cached.** After an outage the next call tries again. There is no circuit breaker, so a long outage under load produces one failing call (with the SDK's retries) per message that needs an uncached key. Key Vault throttles per vault; that behaviour was not measured.

### 5. Authentication: `DefaultAzureCredential` only

The public constructor and the builder extension create `DefaultAzureCredential`, with an optional `ManagedIdentityClientId` for a user-assigned identity. There is no overload that takes a `TokenCredential`. The brief for this work was managed identity and no connection secrets, and a `TokenCredential` parameter would let a client secret credential in through the front.

Consequences, stated rather than hidden:

- `DefaultAzureCredential` tries several sources in order, including environment variables. If `AZURE_CLIENT_SECRET` is set in the environment, it may be used. Sinew does not stop that. In production use a managed identity or workload identity and keep those variables unset.
- Sovereign clouds and a custom authority host are not configurable here and were not tested.
- The tests never construct a credential that signs in. They use an internal constructor that takes a client factory, and that is the seam where tests substitute a fake `CryptographyClient`.

### 6. Failure behaviour

| Condition | Result |
|---|---|
| ID not in the catalog | `GetKeyAsync` returns `null`; the receiver rejects `UnknownKey` (M6). No Key Vault call. |
| Key Vault unreachable, timeout, 401, 403, 404, 429, 5xx on unwrap | `KeyVaultKeyProviderException` naming the key ID and the status, with the SDK exception inside. The send fails; the receive is redelivered. |
| Wrapped value altered, so Key Vault refuses it (400) | The same exception. Not `null`, not `DecryptFailed`. A corrupt catalog is a deployment problem and should be loud. |
| Wrapped value malformed, names another host, key or algorithm | The same exception, before any call. The message never contains the value. |
| Unwrapped length is not 32 bytes | The same exception. |
| `CurrentKeyId` missing, invalid or without a wrapped key | The same exception from `GetCurrentKeyIdAsync`, so staging fails. |
| Caller cancels | `OperationCanceledException`, not wrapped. |
| Wrap fails in `CreateWrappedKeyAsync` | The same exception; nothing is returned. |

Nothing in this table produces a plaintext message, a zero key or a retry inside the provider. Redelivery limits are the consumer's (roadmap 0.3).

### 7. Observability

Two counters on the `Sinew` meter, documented in the [metrics reference](/reference/metrics): `sinew.keyvault.calls` (tags `sinew.keyvault.operation` = `wrap` or `unwrap`, `sinew.keyvault.outcome` = `success` or `failure`) and `sinew.keyvault.cache.hits`. Tags are fixed words, never key IDs. Failures are logged at warning with the key ID and the status, with no value. The earlier design listed a duration histogram, `sinew.encryption.kms.duration`; it is not built.

### 8. Start-up check: optional

`VerifyOnStartup` (default `true`) adds a hosted service that unwraps the current key and fails host start if it cannot. The default was changed from off to on by the product owner on 2026-12-07, because a default is part of the contract after 1.0: a wrong key URI or a missing permission should show at deployment, not on the first message. A service that must start during a Key Vault outage sets `VerifyOnStartup = false`. `CheckAsync` is public for a health check or a deployment gate.

### 9. Package: `Sinew.Messaging.KeyVault`, folder `src/Providers`

The design pages planned one `Sinew.Cloud.Azure` package for the Key Vault provider and the Blob claim-check store. This is a separate package named for what it plugs into, so a service that wants Key Vault does not take the Blob SDK and the reverse. The repository had `Stores` and `Transports` and no folder for providers; `Providers` is new. Dependencies, all Microsoft and MIT: `Azure.Security.KeyVault.Keys` 4.10.2 and `Azure.Identity` 1.21.0. The package does not claim Native AOT or trimming (its project file sets no `IsAotCompatible` property), and Native AOT publish with the Azure SDK was not run.

## Consequences

- A service with Key Vault keys needs two operator steps the static providers do not: create a Key Vault key, and create and distribute wrapped data keys.
- Reading a message after an outage that outlasts the cache is not possible until Key Vault answers. Messages are redelivered, not lost.
- The Key Vault key must outlive every message it protects, through its data keys. Destroying it is crypto-shredding for everything under data keys it wrapped, subject to the vault's soft-delete and purge-protection settings.
- Public API of the package: `KeyVaultMessageKeyProvider` (`CreateWrappedKeyAsync`, `CheckAsync`, the two interface methods), `KeyVaultKeyProviderOptions`, `KeyVaultKeyProviderException`, `KeyVaultRegistration.UseKeyVaultKeyProvider`.

### Not bound to the ID

RSA-OAEP in Key Vault has no label, so a wrapped value is not bound to the key ID it is stored under. Someone who can write configuration can put wrapped key A under ID B. Messages written under B are then encrypted with key A. That does not expose plaintext to anyone without unwrap permission, and the associated data still binds each ciphertext to its message and its key ID, but it breaks the idea that an ID names one key. Protect write access to the catalog like any deployment setting. Binding the ID would need the ID inside the wrapped plaintext (key material plus ID, unwrapped and checked), which changes the format and was not done.

## Not built

- Re-wrapping data keys under a newer Key Vault key version.
- Automatic creation and rotation of data keys; a catalog the library writes (option D).
- A `TokenCredential` overload, sovereign clouds, Managed HSM `A256KW` keys.
- Per-tenant keys. The tenant is passed to `GetCurrentKeyIdAsync` and ignored, as in the built providers.
- A circuit breaker for a long outage; a duration histogram.
- AWS KMS and Google Cloud KMS providers.

## What was verified

Windows 11, .NET 10.0.115 and 11.0.100 SDKs, 2026-12-06: unit and integration tests of the provider against a fake `CryptographyClient` (a subclass the tests inject through an internal constructor). The fake wraps with AES-GCM under a per-version secret and answers with the status codes the service documents (400 for a bad ciphertext, 403 for a disabled key, 404 for an unknown version), so a wrapped key can be read only by asking for the version that wrapped it. Covered: round trip through the real `MessageSerializer`, rotation of the Key Vault key and of the data key, cache expiry (absolute lifetime, capacity, eviction order, single flight, cancellation of one caller, timeout), outage on send and receive, altered, malformed, foreign-vault, foreign-key, wrong-algorithm and wrong-length values, log and exception content, metrics, registration, start-up check. The exact test count is in `docs/engineering/stages.md`. Mutation checks (removing the vault host check; returning a zero key on failure) made the tests fail.

**Not verified:**

- **Any real Key Vault.** No Microsoft emulator implements the Keys data plane, so nothing here has called the service. Unchecked assumptions about it: that a wrap result's key ID carries the version for a version-less client (the provider throws if not); that `RSA-OAEP-256` is accepted for the key type and size an operator picks; the status codes in the table above; whether the SDK wraps locally with the public key or remotely (and so whether the identity needs `get`); latency and throttling; managed identity token acquisition in AKS, Container Apps and App Service.
- **An independent cryptography review.** The primitives are the platform's and the service's. The construction (a data key wrapped by an RSA key, a catalog value format, a cache) is ours.
- **The fake against the SDK.** The fake overrides `WrapKeyAsync` and `UnwrapKeyAsync` on `CryptographyClient`. If the SDK's real client behaves differently from this reading of its documentation, the tests would not show it.
- Native AOT and trimming with `Azure.Security.KeyVault.Keys` and `Azure.Identity`; FIPS mode; sovereign clouds; throughput, latency and cost (no benchmark was run).
- Soft-delete and purge-protection interplay with a disabled or deleted key version.

## Answers from the product owner (2026-12-07)

1. The catalog-in-configuration model is accepted. A library-owned store can be added later without breaking it.
2. No re-wrap operation for 1.0. `RewrapKeyAsync` can be added in a minor release; the value format already carries the key version. An old Key Vault key version must stay enabled while data keys it wrapped are in use.
3. `DefaultAzureCredential` only. No `TokenCredential` overload: it would admit a client-secret credential (invariant 3) and put `Azure.Core` into the public API.
4. `VerifyOnStartup` defaults to on. See section 8.
5. The package name `Sinew.Messaging.KeyVault` and the `Providers` folder stay. The package ID is permanent once published.
