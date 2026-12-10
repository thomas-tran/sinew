# Threat model

Status: **draft by the author's side, not independently reviewed.** Release gate 3 ([v1 plan](v1-plan.md)) asks for a threat model reviewed by someone other than the person who wrote the code. This page is the input to that review. Nobody outside the project has read it or attacked the code. Treat every "Mitigated" below as "the code does this and a test says so", not as "an expert agrees it is enough".

Written 2026-12-07 against `develop` at `3f9166e` plus `wt/release-readiness`. The design-level model is in [Security model](../design/security.md); this page is narrower and checks the claims against the code that exists.

## How to read it

- **Mitigation** names a file or test. Where the mitigation is only designed (documented, not coded), the row says **Not implemented** and the threat stays open.
- **Residual risk** is what remains with the mitigation in place.
- **Not verified** marks things I did not exercise: no test covers them, or the test only covers a fake.
- STRIDE letters: Spoofing, Tampering, Repudiation, Information disclosure, Denial of service, Elevation of privilege.
- Test pointers are to files under `tests/`. A pointer shows that a test exists, not that the test is sufficient.

## Scope and assumptions

In scope: the packages in this repository as a library inside an adopter's service, the `dotnet sinew` tool, and the release pipeline.

Out of scope: the adopter's handlers, their identity provider, broker and database configuration, network controls, and the Azure services themselves. Sinew can only make a safe default available.

Assumptions (each is a risk if false):

1. The broker, database and Key Vault are reached over TLS with a workload identity. Sinew does not check this.
2. Anyone who can write to the outbox, inbox or quarantine tables is already trusted at the level of the service's database role.
3. Anyone who can publish to a topic is **not** assumed to be trusted. Messages from a topic are untrusted input.
4. The host process is not hostile to itself. There is no isolation between handlers.

## Assets

| # | Asset | Why it matters |
|---|---|---|
| AS1 | Handler execution (who may run which route) | The access Gate is the only check between a caller and business code |
| AS2 | Message content | May hold personal data; contracts can be marked encrypted |
| AS3 | Message integrity and origin | A forged or altered message becomes business action |
| AS4 | Data keys and the key-wrapping key | Loss exposes every encrypted message |
| AS5 | Store tables (outbox, inbox, quarantine, receipts, sagas, schedules) | Tampering changes what is delivered or suppressed |
| AS6 | Availability of the relay and consumers | A stuck relay or a poison message stops a business flow |
| AS7 | The released packages | Consumers run them with the service's privileges |
| AS8 | The audit trail (logs and counters) | Needed to investigate a denial or a replay |

## Findings

These are defects or gaps found while writing this page. Confidence is how sure I am the behaviour is real (checked in code); severity is for a production adopter, my estimate. IDs are referenced from the component tables.

| ID | Finding | Confidence | Severity | Status |
|---|---|---|---|---|
| F1 | Quarantine list, get, resolve and replay have no tenant scoping and no caller check. The `actor` is a caller-supplied string, so the audit field is unauthenticated (`QuarantineService.cs`, `PostgreSqlMessageStore.cs`) | High | Medium (High once multi-tenant is used) | Accepted, documented (owner, 2026-12-07). `QuarantineService` is an operator-only API with no authorization; the host must protect it. See the [quarantine guide](../guide/durability/quarantine.md). `QuarantineQuery.Tenant` is an optional listing filter, not an access check; `GetAsync`, `ReplayAsync` and `DiscardAsync` act on any ID. Since 2026-12-09 `MapSinewQuarantine` ([ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md)) gives hosts a ready endpoint that cannot be mapped without a named authorization policy and records the caller's verified `sub` as the actor, so the actor is authenticated there. It still has no tenant scoping: an operator who passes the policy sees every tenant. Tested in `QuarantineEndpointTests`; not tested behind a real identity provider |
| F2 | The HTTP caller kind is derived by a heuristic. A non-Entra service token that carries `sub` can be classified as User (`HttpCaller.cs`) | Medium | Medium | Accepted, documented (owner, 2026-12-07). `EntraAppOnly` handles app-only tokens correctly. For any other identity provider the rule is fixed: a token with a `sub` claim and no `idtyp=app` claim is a User; anything else is a Service, identified by `client_id`, `azp`, `appid` or `sub`. `HttpCaller` is internal, so there is no public mapper. The endpoint helper sets the caller itself from the validated token, so a caller set earlier in middleware is replaced. An adopter whose provider issues service tokens with `sub` has to add an `idtyp=app` claim to them (for example in an authentication handler or claims transformation); a public hook may follow in 1.1. See [HTTP guide](../guide/http.md) |
| F3 | Envelope headers and attribute values have no explicit size limit in the parser; only the transport limit bounds them (`EnvelopeFormat.cs`) | Medium | Low | Fixed for received CloudEvents headers: `EnvelopeLimits` (256 headers, 256-character names, 8192-character values by default) in `CloudEventsHeaders.TryRead`, tests in `EnvelopeLimitsTests`. Not covered: the plain-properties profile in `Sinew.Interop`, the stored form read by the relay (written by Sinew, read from its own store), a sender that stages a header over the limit (the receiver quarantines it), and JSON depth |
| F4 | On Service Bus, sender-controlled application properties in the reserved namespace can influence the delivery count and native id read by the mapping (`ServiceBusMessageMapping.cs`) | Medium | Low | Open. Not verified against a live broker |
| F5 | `SagaState.Id` and `SagaState.Version` have public setters; the runtime reads `Id` when it saves the record and builds the timeout message, so a handler that assigns it moves where the saga is saved (`Sagas/Saga.cs`, API review B5) | High | Low (handler code is trusted, but it is a footgun) | Fixed: both setters are now `internal`, with a test (`SagaStateShapeTests`) |
| F6 | Exception messages from the idempotency executor include the correlation and receipt keys | Medium | Low | Fixed: the receipt and saga store exceptions and the saga host rejection name lengths, not values (`KeysInExceptionMessagesTests`, `PostgreSqlKeysInExceptionMessagesTests`). `SagaConflictException.Key` and the `ReceiptKey` and `SagaKey` structs still hold the values, and a record struct prints them in `ToString`, so do not log those objects. The EF Core store has the same fix without its own test |
| F7 | Idempotency results (the stored return value of a handler) are not encrypted, even when the message was | High | Medium for adopters whose handlers return personal data | Accepted, documented (owner, 2026-12-07). Results are stored as returned. Encrypt inside the work function or return no personal data. See the [idempotency guide](../guide/durability/idempotency.md). An opt-in result protector may follow after 1.0 |
| F8 | `MessageKey` is never zeroed; the plaintext data key lives until garbage collection (`Encryption/MessageKey.cs`) | High | Low | Open. .NET gives no reliable way to guarantee erasure. Zeroing on dispose was looked at and not done: `MessageKey` is a class that providers hand to every caller and the Key Vault cache keeps for its lifetime, nothing owns it exclusively, and a key zeroed while a send or receive still holds it would encrypt or fail under an all-zero key. Doing it safely needs a decision on key lifetime (leases or reference counts on `IMessageKeyProvider`, which is public API). The base64 text in configuration and the copy inside `AesGcm` would remain either way |
| F9 | `dotnet sinew` runs `dotnet build` when the target is a `.csproj` (`TargetResolver.cs`). That executes the project's build, including analyzers and MSBuild targets. Pointing it at an untrusted project is code execution | High | Medium for the tool, none for the library | Accepted, documented (owner, 2026-12-07). Documented in the [diagnostics guide](../guide/diagnostics.md). The tool prints a one-line notice to standard error before it builds a project and its help text states the risk |
| F10 | The route manifest is metadata read from an assembly; any assembly can contain a forged manifest (`AssemblyRouteReader.cs`). It is a description, not a proof of what runs | High | Low | Open. The CLI should not be treated as an authorization source |
| F11 | Retention deletes inbox dedupe rows. A message replayed after the retention window is accepted as new | High | Medium by design | Open. This is a documented trade-off; the threat is a broker that redelivers or an attacker who holds an old message. Message expiry (`ttl`) is the control; check it is on |
| F12 | `EnsureAsync` creates schema, so the role that calls it needs DDL rights. Running it with the application's runtime role gives that role more power than it needs | High | Low | Open. Use a migration role and run `EnsureAsync` only there |
| F13 | Closed-source Microsoft packages in the dependency graph (CodeCoverage, SNI.runtime, NativeInterop) are test-only and closed source, so they fall under the rule's exception for test-only Microsoft tooling; DispatchR has no licence metadata in its nuspec | High | Medium (release blocker for the licence rule) | Accepted (owner, 2026-12-07) as test-only Microsoft tooling, which the reworded licence rule allows with a justification; DispatchR is benchmarks only. See [dependency licences](dependency-licences.md) |
| F14 | Not implemented, only designed: JWS-signed envelopes, per-tenant keys, tenant allowed-scope, multi-tenancy, an `IAuditSink` | High | n/a | Open. The design page describes them; the code does not have them |
| F15 | Clock skew between hosts is not detected. Every lease, claim and due decision uses the calling host's `TimeProvider`, and the store passes the time to SQL as a parameter, so the database clock is not the referee. A relay whose clock is ahead by more than a lease's remaining life can take a live lease and send a row twice (the inbox absorbs the duplicate); scheduled messages are early or late by the skew | High | Low to Medium | Accepted, documented (owner, 2026-12-07). Keep host skew at or below one sixth of `LeaseTtl` (5 s with the default 30 s). See [clock skew tolerance](../guide/operations/failure-behaviour.md#clock-skew-tolerance). A skew probe is planned for 1.1 |

### Fixed on this branch

- F5: `SagaState.Id` and `SagaState.Version` setters are `internal`. The runtime assigns both after loading, so only the framework sets them. The change is to an unshipped API, so it costs nothing now. Test: `tests/Sinew.Messaging.Tests/Checkout/SagaStateShapeTests.cs`.

## Components

### 1. Envelope and wire profiles

Assets: AS3, AS2, AS6. Attacker: anyone who can publish to a topic or queue the service reads.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S | Message claims a source or type it does not have | Contract allowlist: type must match a registered contract; id and source go through `IdRules.cs`. `EnvelopeFormatTests.cs`, `MessageSerializerTests.cs`, golden files in `tests/Sinew.Messaging.Tests/Golden/` | `source` is a claim, not an identity. No origin proof until signed envelopes exist (F14). Not verified for a hostile publisher on a shared topic |
| T | Header or payload altered in transit | Encrypted contracts (envelope v2) bind headers as AAD, so a changed header fails authentication. `tests/Sinew.Messaging.Tests/Encryption/*` | Plaintext contracts have no integrity check beyond the transport |
| T | Malformed envelope crashes the consumer | Parser rejects with a reason and the message is quarantined or dead-lettered, not thrown to the host. `EnvelopeFormatTests.cs` | F3: limits apply to received CloudEvents headers only, see F3 |
| D | Oversized or deeply nested payload | Decoding is by the registered codec; the transport limit applies | F3. No depth limit set by Sinew; System.Text.Json default depth applies. Not verified |
| E | A message type not in the allowlist reaches a handler | The serializer rejects unknown types (`UnknownContract`) before decoding | Registered contracts only; a registered but dangerous contract is the adopter's decision |

### 2. Access Gate and caller kinds

Assets: AS1. Attacker: an unauthenticated or under-privileged caller, or a message with no caller.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S | Caller identity forged inside the process | The Gate reads the caller from the ambient accessor; the HTTP layer builds it from the validated principal (`HttpCaller.cs`) | F2: kind classification is a heuristic for non-Entra tokens |
| E | A route with no `[Access]` policy runs for anyone | The Gate fails closed: unknown or missing policy denies and logs. `Unknown_policy_is_denied_and_logged` in `tests/Sinew.AspNetCore.Tests/*`, `tests/Sinew.Tests/AccessTests.cs` | Report-only mode lets denied calls through by design and counts them (`sinew.entra.app_only.denied`, `sinew.mode`); leaving it on is a configuration error. Not verified in production |
| E | An event handler runs with a stronger caller than the sender had | Event delivery runs as `System` or the configured caller kind (`EventDelivery.cs`); the original caller is not trusted | Handlers run with whatever that kind may do; keep `System` policies narrow |
| R | A denial cannot be traced | Denials are logged and counted | No `IAuditSink` (F14); logs are the only record |

### 3. Entra app-only tokens (ASP.NET Core)

Assets: AS1. Attacker: a holder of a token for another application in the same tenant.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S, E | Another application's token is accepted | Allowlist of application ids, matched after copying into a `HashSet` at build time; a token outside the list yields no caller and is counted and logged. `EntraAppOnlyTests.cs` | Allowlist is only as good as the adopter's list. Not verified against a live Entra tenant |
| E | Allowlist mutated after startup | Copied at build time (`EntraAppOnly.cs`) | The options object remains mutable; copying prevents the effect |
| T | `ReportOnly` left enabled | Counted with a mode tag | Operational |

### 4. Route manifest and CLI

Assets: AS1, AS5. Attacker: a malicious project or assembly given to the tool, or a PR that changes the manifest.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| E | Opening an untrusted project runs code | `AssemblyRouteReader` reads metadata with `System.Reflection.Metadata` and does not load the assembly | F9: a `.csproj` target runs `dotnet build` |
| S | Forged manifest | None. It is a description | F10 |
| T | Manifest drifts from code | The manifest is generated from the same source generator output as the routes | Not an authorization control; I did not check a drift test exists (not verified) |

### 5. Outbox, relay, inbox and stores

Assets: AS5, AS6, AS3. Attacker: a SQL-injection source, a competing relay, a hostile tenant, a database user.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | SQL injection | The PostgreSQL store uses parameters throughout; identifiers come from validated options (`PostgreSqlSchema.cs`); the EF store goes through EF (`StoreDialect.cs`) | Table and schema names from options are interpolated after validation. Not verified by fuzzing; recommend review of every string-built statement |
| T | Two relays send the same row | Fence tokens on claim; stale holders cannot complete (`OutboxRelay.cs`, store conformance kit in `src/Sinew.Testing.Conformance`) | Delivery is at least once; consumers dedupe through the inbox. Host clock skew can make a duplicate send possible (F15) |
| T | Duplicate message processed twice | Inbox dedupe by message id and consumer (`IdempotentExecutor.cs`, conformance tests) | F11: after retention the dedupe row is gone |
| I | Another tenant reads rows | The outbox table has a `tenant` column in its unique key and the idempotency receipt key includes the tenant (`PostgreSqlSchema.cs`, `IdempotentExecutor.cs`) | Quarantine has no tenant filter (F1); multi-tenancy as a feature is design only (F14). Not verified for the other tables |
| D | Poison message blocks the queue | Delivery limit, then quarantine; relay backoff | Capacity of the quarantine table is the adopter's concern |
| E | Runtime role has DDL rights | None in code | F12 |

### 6. Quarantine and replay

Assets: AS3, AS5. Attacker: anyone with access to the quarantine API; an insider replaying messages.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| E | Unauthorised replay or discard | Resolve is guarded by status in the SQL (`WHERE id AND status`), so a record is resolved once | F1: `QuarantineService` has no caller check and no tenant filter. Through `MapSinewQuarantine` the caller must pass the named policy and the actor is the verified `sub`; there is still no tenant filter |
| R | Who replayed what | The actor is stored with the resolution. `MapSinewQuarantine` takes it from the token's `sub` and answers 403 when there is none | Calling the service directly still takes a free string (F1) |
| T | Stored payload altered | Payload is stored as the original bytes, encrypted if the contract is | A database writer can alter plaintext payloads |
| I | The CLI or an endpoint leaks a payload or the token | The list and read responses carry no payload or envelope (`QuarantineEndpointTests`). The tool takes the token only from an environment variable, refuses it over http to a remote host and does not follow redirects (`QuarantineCommandTests`) | A proxy that logs headers; the policy the adopter writes |
| I | Quarantine holds plaintext of failed messages | Encrypted contracts stay encrypted at rest. `The_stored_outbox_row_holds_no_plaintext_*` and the PostgreSQL raw-byte tests | Plaintext contracts are stored in the clear |

### 7. Encryption and Key Vault

Assets: AS2, AS4. Attacker: someone with read access to the broker or the store; a compromised key store.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| I | Plaintext at rest or on the wire | AES-256-GCM per message; v2 envelope; no plaintext fallback when the key store is down (`SerializeAsync_fails_when_Key_Vault_is_down_and_never_produces_a_plaintext_message`) | Metadata (type, ids, sizes, timing) is not encrypted |
| T | Ciphertext or header swapped between messages | AAD binds the envelope fields (`src/Sinew.Messaging/Encryption/PayloadAad.cs`). `tests/Sinew.Messaging.Tests/Encryption/*`, including `PayloadAadTests.cs` | Reviewer should check the AAD field list is complete |
| I | Key or wrapped value in logs | Tests assert logs and exceptions never contain either (`Logs_and_exceptions_never_contain_the_plaintext_key_or_the_wrapped_value`) | Only paths a test drives |
| I | Key kept in memory | None | F8 |
| E | Wrong key id resolves | Unknown id returns null without calling Key Vault; a non-token catalog value is refused | Key rotation procedure is a document, not tested end to end (not verified) |
| T | Nonce reuse | Random nonce per message | The 96-bit random nonce limit applies per data key; at very high volumes per key, rotate keys. Not computed here; reviewer should state the bound |

### 8. Direct publish

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | Direct publish bypasses the outbox and loses a message on crash | Documented as best effort (`DirectPublisher.cs`) | By design; adopters choose it knowingly |
| E | Direct publish used for a contract that requires encryption | Goes through the same serializer | Same as section 7 |

### 9. Service Bus, Functions and Storage Queues transports

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S | Anyone with send rights forges a message | Broker authorization (managed identity, RBAC) is the adopter's | No signed envelopes (F14). Not verified |
| T | Reserved properties set by a sender | Mapping reads known names only | F4 |
| D | Redelivery storm | Delivery count and quarantine; settlement tests in `tests/Sinew.Interop.Tests/BrokerSettlementTests.cs` | Not verified against a live broker |
| T | Storage Queue frame malformed | `MessageFrame.cs` has a format byte and a length prefix for the headers | I did not verify the reader's bounds checks for a truncated frame; Storage Queue's own size limit applies |

### 10. Idempotency receipts, retention and scheduling

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | Same key reused with a different request | Receipt key is tenant + scope + caller key, and a repeat with another request hash is `RequestMismatch` (`IdempotentExecutor.cs`) | The caller computes the hash; a reviewer should check it covers the whole request (`IdempotencyKey.cs`) |
| I | Stored results read by others | Results sit in the store table | F7 |
| I | Keys in exceptions | Messages give lengths only | F6: the key objects still print their values if logged whole |
| T | Replay after retention | Message expiry | F11 |

### 11. Sagas

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | Concurrent updates | The stored record carries a version, and the runtime takes it from the record, not from handler code (`SagaHost.cs`) | Optimistic-concurrency behaviour is in the store conformance kit; I did not re-read it for this page (not verified) |
| D | Timeout storm | Timeout is a message through the normal pipeline | Not verified under load |

### 12. Supply chain and release

Assets: AS7. Attacker: a compromised dependency, a compromised maintainer account, a poisoned CI action, a tampered package.

Owner decision 2026-12-07: **packages are not author-signed.** nuget.org adds its own repository signature on upload. Instead, each release carries a build provenance attestation and an SBOM.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | A package differs from the source tag | Keyless GitHub build provenance attestation for the `.nupkg`, `.snupkg` and SBOM, issued from `release.yml` (`.github/workflows/release.yml`, `attest` job). Consumers run `gh attestation verify <file> --repo thomas-tran/sinew` on the file from the GitHub release | An attestation proves which workflow built the file, not that the source was benign. It covers the bytes the workflow built: a package from nuget.org carries nuget.org's repository signature and does not verify, so the link from a nuget.org package to the attestation is a comparison of entries. In `1.0.0-rc.1.3`, 16 of the 17 nuget.org packages come from an earlier run (commit `237b444`) and match no attestation. Verified on 2026-12-10: all 35 attested files of `1.0.0-rc.1.3` pass `gh attestation verify` |
| T | A build is not reproducible | `PackageContentTests` builds the packages twice and compares entry hashes (`tests/Sinew.Repository.Tests/PackageContentTests.cs`); the release `test` job runs it before `publish` | Covers the packed files, not the toolchain. Not run in the release workflow yet, because the workflow has never been triggered |
| T | A dependency changes under a version | NuGet lock files with locked restore in CI (`GITHUB_ACTIONS=true` sets it); `tests/Sinew.Repository.Tests` | Lock files record hashes of what was restored; a compromised version published before the lock is accepted |
| T | A CI action is replaced | Actions pinned to a full commit SHA, checked by `WorkflowTests` | The SHAs were fetched from the tag, but a tag can be moved; recheck on each update. Not independently reverified in this branch unless a commit says so |
| E | CI token abused | Read-only default permissions; `persist-credentials: false`; no `pull_request_target`; `id-token` and `attestations` write only on the `attest` job; release triggered only by `v*` tags; nothing in the workflows pushes a tag (all asserted by `WorkflowTests`) | Anyone with push rights to tags can trigger a release; protect `v*` tags in repository settings (owner action, not verified) |
| I | The SBOM omits something | Generated by Microsoft `sbom-tool` from the build output | The SBOM covers what the tool finds; completeness not verified |
| T | Licence drift | Offline licence check against an allowlist | F13 |
| S | Typosquat or fake package on nuget.org | Package id prefix reservation is a nuget.org owner action | Not done, not verified |

## What an independent reviewer should look at first

1. Encryption: the AAD field list, nonce generation, key rotation and what happens to old keys (section 7).
2. Quarantine and replay authorization (F1): the endpoints of ADR M16, the policy requirement, the actor from `sub`, the bound on request bodies.
3. Every string-built SQL statement in both stores (section 5).
4. The caller mapping for non-Entra identity providers (F2).
5. Release pipeline: permissions on each job, `attest` before `publish`, and tag protection (section 12).
6. Whether "contract allowlist plus broker authorization" is enough without signed envelopes for a shared topic.

## What this page did not do

- No fuzzing, no penetration test, no dynamic analysis, no dependency vulnerability scan beyond the lock-file audit already in CI.
- No test against live Service Bus, Key Vault or Entra. Where a row says "not verified", only fakes exist.
- No review of the adopter's handlers or deployment.
- Not a compliance statement.
