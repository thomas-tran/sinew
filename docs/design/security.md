---
title: Security design
description: Threat model and security design for Sinew, with the built controls (access guard, contract allowlist, payload limit, encryption, quarantine) separated from signing, audit and the other controls that are not built.
type: design
area: security
verified: 5457b84
---

# Security design

::: info Status
Built: internal-by-default routes with explicit callers and the access guard, identity only from entry adapters, contract registration with rejection of unknown contracts, content types and oversize payloads before handlers run (`RejectReason`, payload limit `MessageSerializerOptions.MaxPayloadBytes`, 1 MiB), AES-256-GCM message-body encryption (`[Encrypted]` or `encrypt: true`) with the Azure Key Vault key provider, analyzer SNW0601 for `[PersonalData]` in an unencrypted message, the access check that runs before a stored response is returned for a repeated HTTP idempotency key, and quarantine whose replay and discard record who resolved a message, when and how. Tested on .NET 10 and .NET 11. Verified against: unit and property tests, PostgreSQL 17.6 and a fake key client. Not verified: an independent cryptography review, any real Key Vault. Not built: signed envelopes, the audit sink and `Sinew.Audit`, `AsSystem` and `ForTenant`, analyzers SNW0101 and SNW0103, redaction of `[PersonalData]` properties, the startup manifest check, claim check, the tenant catalog and quotas, admission limits, the MCP and IoT adapters, AWS and Google Cloud key providers and every `Security:*` and `Consumer:Max*` configuration key. A threat row whose control is in that list is not mitigated by the code today. What the built code does at each boundary, what a writer to the broker controls, and the decisions still open for 1.0 are in the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md). Decision records: [ADR M6](/adr/M6-message-encryption), [ADR M9](/adr/M9-azure-key-vault-key-provider), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

This page is the threat model for Sinew: the trust boundaries, the threats at each one (STRIDE), the controls the framework provides, and the residual risks a service team still owns. It also specifies the deserialization allowlist, workload identity per cloud, encryption and audit.

## Responsibilities

- Make exposure explicit: routes are internal until bound, and every bound route declares an access level.
- Take identity only from entry adapters, never from message content.
- Reject hostile input before deserialization, and never resolve types from the wire.
- Keep tenants apart in every store, key and cache.
- Use workload identity instead of shared secrets wherever the platform allows.
- Encrypt classified payloads end to end, with per-tenant keys where required.
- Audit every privileged action, in a form that cannot be switched off by application configuration.

## Non-goals

- Authentication itself. Sinew consumes ASP.NET Core authentication, broker identity and IoT broker device identity; it does not issue tokens.
- Edge protection (WAF, DDoS mitigation, per-IP limits).
- Securing handler business logic. `IResourceAuthorizer<TMessage>` gives the hook; the rules are the team's.

## Context

Security controls appear at every stage of the [component architecture](/design/#component-map): access in the pipeline ([caller identity and access](/design/caller-identity-and-access)), the manifest gate ([manifest](/design/manifest)), envelope validation in the [consumer host](/design/consumer-host), tenant isolation ([multi-tenancy](/design/multi-tenancy)) and payload encryption ([envelope and codecs](/design/envelope-and-codecs)). User-facing guidance: [access](/guide/security/access), [manifest](/guide/security/manifest), [encryption](/guide/security/encryption).

### Trust boundaries

| # | Boundary | Crossed by |
|---|---|---|
| B1 | Internet or partner network → HTTP binding | Shopper apps, partner systems |
| B2 | AI agent → MCP binding | Support assistant |
| B3 | Broker → consumer host | Messages from other services, possibly other teams |
| B4 | Device → IoT broker → consumer host | Telemetry and device commands |
| B5 | Service → its database and key service | Unit of work, relay, KMS or Key Vault calls |
| B6 | Operator → admin API and CLI | Quarantine, replay, recurring and tenant operations |
| B7 | Developer → CI → package feed | Code, manifest, packages |

### Assets

Business data; messages (including personal data); idempotency receipts and dedupe records (integrity of effectively-once processing); quarantine contents (raw payloads); keys; the manifest; the audit log.

## Data structures and contracts

### Threat model (STRIDE)

::: warning Partly built
The table states the design. Rows that rely on signatures, the audit sink, `AsSystem`, `ForTenant`, SNW0101, SNW0103, the manifest startup check, the tenant catalog, the check of an envelope's tenant against the workload's allowed scope, admission limits, fair queueing, MCP or device callers are not enforced by the code. The consumer host takes the tenant from the envelope as it arrives. Expiry is set with `StageOptions.ExpiresIn`; there is no `[Expires]` attribute. The built controls are listed in the status banner.
:::

| ID | Category | Threat | Controls | Residual risk |
|---|---|---|---|---|
| S1 | Spoofing | Forged user identity at B1 | Identity only from host authentication (verified claims); no identity headers trusted | Misconfigured authentication in the host |
| S2 | Spoofing | Forged or conflicting tenant | Tenant from verified claim, subdomain or route; headers only from `Service` callers; conflict check; catalog status check; envelope tenant checked against the workload's allowed scope | Workload scope misconfigured |
| S3 | Spoofing | Forged producer on a shared topic (B3) | Per-transport identity (managed identity, RabbitMQ user per vhost, Kafka SASL with topic ACLs); send rights only for owning services; optional JWS-signed envelopes | Broker admin compromise |
| S4 | Spoofing | Agent acting with a user's full privileges (B2) | MCP authorization (2026-07-28): OAuth 2.1 token issued for this service via a resource indicator and scoped to the user; audience validated; token never passed through; downstream calls use token exchange (RFC 8693 or Entra on-behalf-of); `Agent` caller kind with `ActingFor` | Over-broad scopes granted by the identity provider |
| S5 | Spoofing | Device impersonation (B4) | Device identity verified by the IoT broker; `Device` caller kind; device routes declare `Callers = CallerKinds.Device` | Stolen device credentials |
| T1 | Tampering | Payload modified in transit | TLS on every hop; AES-GCM authentication for payloads of contracts registered with `encrypt: true`; optional JWS signature over envelope and payload hash | None significant with TLS and signatures |
| T2 | Tampering | Outbox or quarantine rows modified in the database (B5) | Database access control; optional JWS signature applied at staging and verified at consume | Database administrator with signing key access |
| T3 | Tampering | Message replay by an attacker | Dedupe on message ID within retention; `[Expires]`; optional signature time window; operator replay is authorized and audited | Replays older than dedupe retention without signatures |
| T4 | Tampering | Bypassing the access review | Manifest embedded at build; host checks it at startup; CI diff fails on widening without CODEOWNERS approval (SNW0103) | Approver error |
| R1 | Repudiation | Denying a privileged action | Mandatory audit for `AsSystem`, `ForTenant`, `Discard`, replay, quarantine operations, recurring operations, tenant operations | Audit sink outage (buffered, see below) |
| R2 | Repudiation | Denying having sent a message | Envelope `source` plus broker-authenticated producer identity; optional JWS | Shared producer identities |
| I1 | Disclosure | Personal data readable on the broker | `[PersonalData]` marks the property; SNW0601 warns when the message is not `[Encrypted]`; headers carry no personal data (a convention, nothing checks it) | Teams that do not mark the property or suppress the analyzer |
| I2 | Disclosure | Personal data in telemetry, logs or quarantine | `Microsoft.Extensions.Compliance.Redaction` for classified fields; payloads never logged; quarantine keeps encrypted payloads encrypted and browsing is access-controlled | Custom logging in handlers |
| I3 | Disclosure | Cross-tenant data access | Route policy plus `IResourceAuthorizer<T>`; tenant in every framework key; row-level security; per-tenant keys; leakage conformance tests | Business tables without RLS in custom stores |
| I4 | Disclosure | Claim-check blob exposure | Private containers; blobs encrypted; consumers fetch with their own workload identity; no signed URLs in envelopes | Over-broad storage roles |
| I5 | Disclosure | Credentials leaking through headers | Header propagation is allowlist-only; `Authorization`, `Cookie` and token headers are never propagated | None |
| D1 | Denial of service | Request flood at B1 | Admission (adaptive limits, priority shedding), rate limits, edge protection | Edge not configured |
| D2 | Denial of service | Hostile payloads (oversized, deep, huge collections, decompression bombs) | Limits checked before and during deserialization | None significant |
| D3 | Denial of service | A compromised or buggy producer floods a queue | Per-tenant quotas, weighted fair queueing, broker quotas, bounded buffers | Shared-broker capacity |
| D4 | Denial of service | Poison message blocks an ordered key | Poison policy with alert; parked keys visible; operator skip | Operator response time |
| E1 | Elevation | Internal route exposed unintentionally | Internal by default; SNW0101 fails the build for a bound route without `[Access]`; manifest diff | None significant |
| E2 | Elevation | Agent calls a route meant for users only | A route is an agent tool only if `[Access]` lists `CallerKinds.Agent`; new agent-callable routes show in the manifest diff | Policy granted too widely |
| E3 | Elevation | Confused deputy in nested calls | Explicit caller context; elevation only via `AsSystem(reason)` on routes that accept `System`; always audited | None significant |
| E4 | Elevation | Deserialization gadget attack | No type names on the wire; manifest allowlist; source-generated codecs; no type-name-based polymorphism | None significant |
| E5 | Elevation | Operator replays into another tenant or route | Operator role scoped to tenant and route; replay passes the same contract and tenant checks | Over-scoped operator roles |
| E6 | Elevation | Supply-chain compromise | Locked restore, pinned actions, SBOM and build provenance attestation (packages are not author-signed; nuget.org signs on upload); adapters and generators are build-time references only | Upstream compromise before detection |
| E7 | Elevation | Over-privileged workload identity | Least-privilege roles per route: producers send only, consumers receive only; relay and consumers can use separate identities | Convenience-driven broad roles |

## Algorithms

### Deserialization allowlist

::: warning Partly built
Built: contracts are registered with `AddContract<T>`, a message with an unknown contract is rejected as `UnknownContract` before deserialization, and the payload size, content type and expiry are checked (`Oversize`, `UnsupportedContentType`, `Expired`). Wire types are never resolved from names. Not built: the manifest-derived allowlist, the `Consumer:MaxDepth`, `MaxStringLength`, `MaxCollectionLength` and `MaxCompressionRatio` keys, MessagePack, Protobuf and Avro codecs, and decompression limits. The step list below is the design.
:::

1. The generator builds, per service, a frozen map from (`type`, version) to a generated codec delegate, from the manifest's consumed contracts.
2. The consumer host validates the envelope before touching the payload: size, required CloudEvents attributes, expiry, allowlist lookup, content type, tenant scope ([consumer host](/design/consumer-host)). Unknown contracts are quarantined as `UnknownContract`.
3. Codec rules:
   - System.Text.Json with source-generated contexts only; `MaxDepth` 64; maximum string length and collection count (`Consumer:MaxStringLength` 1 MiB, `Consumer:MaxCollectionLength` 100,000).
   - Polymorphism only for closed hierarchies known at compile time (generated polymorphism configuration on .NET 10; closed hierarchies and unions on .NET 11). No `$type` resolution to arbitrary types.
   - MessagePack: generated formatters only; typeless resolvers are rejected at startup.
   - Protobuf: generated message types only.
   - Avro: the reader schema is fixed at build time; the schema registry is used only to fetch writer schemas for allowlisted subjects.
   - Compressed payloads: decompressed size limit equal to the route's maximum message size times `Consumer:MaxCompressionRatio` (10).
4. Unknown JSON members are ignored for compatibility; they are never instantiated.

### Not built: Signed envelopes (optional)

::: warning Not built
Signing is design intent. No JWS code, `Security:Signing:*` key, `SignatureInvalid` or `ReplayWindowExceeded` reason exists.
:::

When `Security:Signing:Enabled` is set for a route:

1. At staging, the producer signs a JWS (detached payload) over `id`, `type`, `source`, `tenant`, `time` and the SHA-256 of the payload bytes, with a key identified by `kid`.
2. The signature travels as an envelope extension.
3. The consumer verifies it in validation step 4, before decryption and deserialization, using public keys from a configured key set (rotated by `kid`). Failures are quarantined as `SignatureInvalid`.
4. Optionally, messages whose `time` is older than `Security:Signing:MaxAge` (default: the dedupe retention) are rejected as `ReplayWindowExceeded`.

### Payload encryption

Built (ADR [M6](/adr/M6-message-encryption)): a contract whose type is marked `[Encrypted]`, or that is registered with `encrypt: true`, is encrypted with AES-256-GCM. The stored payload is `nonce (12 bytes) || ciphertext || tag (16 bytes)`, with a fresh random nonce per message. The envelope carries the key ID, the algorithm and the scheme version. Receivers read scheme versions 1 and 2; senders write version 2.

The associated data is built from a fixed magic string, the key ID, the algorithm, the scheme version, the message ID, the contract name and version, and the tenant (a flag byte, then the tenant when there is one). Each text field is length-prefixed, so moving characters from one field to the next cannot give the same bytes. Scheme version 1 stops there. Scheme version 2 adds the expiry: a flag byte, then the expiry as UTC ticks when the message has one. Because the scheme version is itself bound, a version 2 message relabelled as version 1 to drop the expiry fails authentication. The other envelope headers are not bound. A version 1 message, staged by a build before scheme 2 was added (after `1.0.0-rc.1.3`), has an unbound expiry. A build that reads only version 1 refuses version 2 as `InvalidEnvelope`, so receivers are upgraded before senders.

Key providers in the code: `StaticMessageKeyProvider` (fixed keys in memory), `ConfigurationMessageKeyProvider` and `KeyVaultMessageKeyProvider`; `IMessageKeyProvider` is the extension point for a vault or KMS. The Azure Key Vault provider keeps wrapped data keys in configuration under a key ID, not in the envelope ([ADR M9](/adr/M9-azure-key-vault-key-provider)). See the [encryption guide](/guide/security/encryption) for what exists.

The list below is the original design, kept as the record. `Tenancy:DataKeyCacheTtl`, `key_ref`, per-tenant keys in the library and the AWS and Google Cloud providers are not built. Where it disagrees with the paragraphs above, they win.

- `[Encrypted]` contracts use AES-256-GCM with a 96-bit random nonce per message.
- Data keys are generated locally, wrapped by the key-encryption key (Key Vault, AWS KMS or Cloud KMS; per tenant when `key_ref` is set) and cached for `Tenancy:DataKeyCacheTtl`.
- The envelope carries the key reference, key version and wrapped data key; headers needed for routing stay readable.
- Associated data binds the ciphertext to `id`, `type`, version and tenant, so a ciphertext cannot be moved to another message or tenant.
- Rotation: new messages use the newest key version; old versions stay available for at least the longest retention (dedupe, quarantine, claim check).
- Claim-check blobs are encrypted the same way. As built, they are named after the hash of the ciphertext, and a lifecycle rule of the storage account deletes them ([ADR M19](/adr/M19-claim-check)).
- Card data never enters messages; only payment tokens do, which keeps the messaging path out of card-data scope.

### Encryption in transit and at rest

::: warning Partly built
The TLS and at-rest statements are guidance. The startup refusal for disabled certificate validation and `Security:AllowUnvalidatedCertificates` are not built.
:::

- TLS 1.2 or later (1.3 preferred) to every broker, database and key service. In `Production`, startup fails if a connection disables certificate validation (for example `TrustServerCertificate=true`) unless `Security:AllowUnvalidatedCertificates` is set, which is itself audited.
- MQTT devices use mutual TLS where the IoT broker supports it.
- At rest: the database and broker's own encryption (TDE, storage encryption), plus payload encryption for classified data. Backups inherit both.

### Workload identity and secrets per cloud

::: warning Partly built
Guidance only. The code uses `DefaultAzureCredential` in the Azure Service Bus registration and the Key Vault provider. [`sinew topology`](/guide/diagnostics#topology) lists the rights each identity needs. `Security:WarnOnSharedKeys` is not built, no command writes role assignments, and no AWS or Google Cloud adapter exists.
:::

The rule: no shared keys in configuration when a workload identity exists. In `Production`, startup warns when a connection string contains a shared access key or password (`Security:WarnOnSharedKeys`, default `true`).

| Concern | Azure | AWS | Google Cloud |
|---|---|---|---|
| Workload identity | Managed identity; Microsoft Entra Workload ID on AKS | IAM roles: EKS Pod Identity or IRSA, ECS task roles, Lambda execution roles | Service accounts; Workload Identity Federation for GKE, and for workloads outside Google Cloud |
| Broker access | Service Bus and Event Hubs data sender / data receiver roles per entity | SQS and SNS IAM policies per queue and topic (`sqs:SendMessage`, `sqs:ReceiveMessage`, `sqs:DeleteMessage`, `sqs:ChangeMessageVisibility`, `sns:Publish`); MSK IAM authentication | Pub/Sub publisher and subscriber roles per topic and subscription |
| Database access | Entra authentication for Azure SQL and Azure Database for PostgreSQL | IAM database authentication for RDS and Aurora; fine-grained IAM for DynamoDB | IAM database authentication for Cloud SQL |
| Keys | Key Vault keys with wrap and unwrap permissions only | KMS key policies; encryption context includes the tenant and can be required by a policy condition | Cloud KMS encrypter/decrypter role per key |
| Remaining secrets | Key Vault references | Secrets Manager with rotation (for example Amazon MQ for RabbitMQ credentials) | Secret Manager |

On-premises: a RabbitMQ user per service and vhost with per-exchange permissions; Kafka SASL/SCRAM or mutual TLS with topic ACLs; secrets from the organization's vault.

Least privilege per route: the relay identity needs send rights only on the destinations of the service's routes; the consumer identity needs receive rights only on its subscriptions. The route manifest lists neither set, because destinations and subscriptions are configured at run time. The service writes both with `MessagingTopology.ToJson()`, and `sinew topology` shows them with the right, the entity and the identity. A consumer can also need a send right, for a retry or a dead-letter queue ([ADR T1](/adr/T1-topology-and-environment-check)). Granting the rights stays in your infrastructure templates.

### Not built: Audit

::: warning Not built
The audit sink and audit records are design intent. The `Sinew.Audit` category has one event, for a scope that `CreateSystemScope` created. The built record of operator actions is on the quarantine record: when a replay succeeds or a discard happens, the store writes the status (`Replayed` or `Discarded`), `resolved_by`, `resolved_at` and, for a discard, `resolution_note`, and the service logs the actor. Only the first resolve is kept, a replay that still fails is only logged, and `RetentionOptions.ResolvedQuarantine` deletes resolved records. `resolved_by` is whatever string the caller of `QuarantineService` passes; `MapSinewQuarantine` passes the caller's `sub` claim, or `ClaimTypes.NameIdentifier` when there is none, and refuses a caller with neither.
:::

Audited actions (always, not configurable): `AsSystem` and `ForTenant` calls; `Discard` error actions; quarantine replay and discard; recurring pause, resume and trigger; tenant catalog changes, moves, onboarding and offboarding; access-widening approvals recorded by CI; disabling certificate validation. Sampled: consumer authorization denials (every denial counted, first per minute per route and workload recorded in full).

Audit record:

| Field | Content |
|---|---|
| `timestamp` | UTC |
| `actor` | Caller kind, user, service or agent ID, `ActingFor` |
| `action` | Stable action name, for example `quarantine.replay` |
| `target` | Route, tenant, message IDs or schedule name |
| `reason` | Required for `AsSystem`, `Discard`, replay and tenant operations |
| `outcome` | Success, denied or failed, with error code |
| `trace_id` | Correlates with traces |

Records go to an `IAuditSink` (added by this design). The default sink writes to an append-only audit table in the service's store, through a role that may insert but not update or delete, and emits a structured log event in the `Sinew.Audit` category for SIEM export. If the sink is unavailable, privileged operator actions fail closed; `AsSystem` calls inside handlers buffer audit records in the same transaction as the business change, so they cannot be lost.

## Concurrency and failure analysis

::: warning Partly built
Rows for signatures, the audit sink, the manifest diff and tenant keys describe unbuilt controls. `UnknownContract` and the key-service rows apply as written. Reason names in code are `DecryptFailed` and `UnknownKey`, not `DecryptionFailed`, and `Oversize`, not `Oversized`. There is no `AccessDenied` reason: an access denial in the consumer is an exception, which the failure policy retries like any other (the default then rejects it as `RetriesExhausted`). There is no `SignatureInvalid` or `TenantNotAllowed` reason.
:::

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Unknown contract or version arrives | Allowlist miss | Quarantine `UnknownContract` | No untrusted type is instantiated |
| Signature invalid or key unknown | JWS verification | Quarantine `SignatureInvalid` | Unsigned or forged messages never reach handlers |
| Key service unavailable | Wrap or unwrap failures | Producers: transaction fails (nothing staged unencrypted). Consumers: transient failure, retried | Classified data never sent in clear |
| Key destroyed | The provider no longer knows the key ID | Refused as `UnknownKey`, not retried; expected after offboarding | Crypto-shredding is effective |
| Audit sink down | Write failure | Operator actions denied; handler audit committed transactionally | No unaudited privileged action |
| Access widened without approval | Manifest diff in CI | Build fails | Every widening reviewed |
| Consumer denied by policy | Access stage | An exception: the failure policy retries it, and the default then refuses it as `RetriesExhausted` | Denied work never reaches the handler |

## Performance considerations

These are design statements, not measurements.

- Access decisions for consumers are cached per (workload identity, route, tenant) for a short lifetime; batch handlers authorize once per batch.
- AES-GCM uses hardware acceleration; data-key caching avoids a key-service call per message.
- Signature verification adds one asymmetric verify per message; enable it on routes that cross team or trust boundaries, not on every internal stream.
- Validation before deserialization is cheaper than deserializing hostile input, so it also protects throughput.

## Not built: Configuration

::: warning Not built
No key below is read by the code. The built options are properties such as `MessageSerializerOptions.MaxPayloadBytes`; see the [configuration reference](/reference/configuration).
:::

| Key | Default | Notes |
|---|---|---|
| `Security:Signing:Enabled` | `false` | Per route override |
| `Security:Signing:MaxAge` | Dedupe retention | |
| `Security:WarnOnSharedKeys` | `true` | |
| `Security:AllowUnvalidatedCertificates` | `false` | Audited when `true` |
| `Consumer:MaxDepth` | 64 | |
| `Consumer:MaxStringLength` | 1 MiB | |
| `Consumer:MaxCollectionLength` | 100,000 | |
| `Consumer:MaxCompressionRatio` | 10 | |
| `ClaimCheck:Retention` | 7 days | |

## Not built: Observability

::: warning Not built
Of the signals below, only `sinew.quarantine.added` is emitted today, and the code also emits `sinew.quarantine.resolved` (tag `sinew.resolution`: `replayed`, `released` or `discarded`). `sinew.access.denied`, `sinew.audit.*` and `sinew.encryption.kms.duration` are not. See the [metrics reference](/reference/metrics).
:::

| Metric | Type | Meaning |
|---|---|---|
| `sinew.access.denied` | Counter | Tags `route`, `caller_kind` |
| `sinew.quarantine.added` | Counter | Tag `sinew.reason`, a `RejectReason` code. Security-related and built: `UnknownContract`, `Oversize`, `UnsupportedContentType`, `Expired`, `EncryptionRequired`, `UnknownKey`, `DecryptFailed`. Not built: `SignatureInvalid`, `TenantNotAllowed`, `AccessDenied` |
| `sinew.audit.records` | Counter | Tag `action` |
| `sinew.audit.failures` | Counter | Alert on any |
| `sinew.encryption.kms.duration` | Histogram | Key-service latency |

Security events never log payloads or tokens; identifiers classified as personal data are redacted.

## Testing

::: warning Partly built
Only the encryption, contract-rejection, quarantine and SNW0601 tests exist. The fuzzing and policy-test items and the other two analyzers belong to unbuilt controls, and CK-T19, CK-T22 and CK-S13 are design names that were not verified against the conformance kit.
:::

- **Conformance kit:** hostile ingress (CK-T19), replay and redrive authorization (CK-T22), cross-tenant leakage (CK-S13) ([testing strategy](/design/testing-strategy)).
- **Policy tests (stage 2):** default deny, bypass attempts through nested calls, `AsSystem` on routes that do not accept `System`, agent calls to user-only routes.
- **Fuzzing:** structure-aware fuzzing of envelope headers and JSON payloads against the validation and codec path, run in CI on a time budget.
- **Analyzer tests:** SNW0101, SNW0103 and SNW0601 fire as specified.
- **Fault suite target:** 0 unauthorized handler calls (architecture section 8.8).

## Open questions

- Internal-by-default for unbound routes needs security sign-off that in-process trust is acceptable (architecture section 19).
- Whether signed envelopes should become the default for routes that cross team boundaries.
- Whether the audit hash chain (each record carries the hash of the previous) is required, or append-only permissions plus SIEM export are enough.
