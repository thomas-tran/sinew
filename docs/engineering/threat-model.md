# Threat model

Status: **written by the author's side, reviewed outside the project on 2026-12-10.** Release gate 3 ([v1 plan](v1-plan.md)) asks for a threat model reviewed by someone other than the person who wrote the code. A source review read this page and the code at `d70d947` on 2026-12-10, and the owner accepted it as that review ([decisions](v1-decisions.md) item 13). Its findings are in the table below and in [Decisions for 1.0](#decisions-for-10). It was not a dedicated cryptography review, and no one has attacked a running deployment. Treat every "Mitigated" below as "the code does this and a test says so", not as "an expert agrees it is enough".

Written 2026-12-07 against `develop` at `3f9166e` plus `wt/release-readiness`. Updated 2026-12-10 against `develop` at `d7b8d31`, after the fixes listed under Unreleased, Security in the [changelog](../../CHANGELOG.md): findings F1 to F4, F11 and F16 to F19, components 1, 2, 5, 6, 7, 9 and 10, and the sections [Broker trust](#broker-trust) and [Decisions for 1.0](#decisions-for-10). The owner decided those three items the same day; F17 and F18 are fixed. Updated 2026-12-25 for findings F20 to F31, the claim check and the new Azure packages, after a self-assessment against the [OWASP Top 10](../guide/security/owasp-top-10.md). No one outside the project has reviewed that update. The design-level model is in [Security model](../design/security.md); this page is narrower and checks the claims against the code that exists.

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

## Broker trust

Assumption 3 makes every received message untrusted. This section states what the broker, or anyone who can write to a queue or topic the service reads, controls. Checked against `MessageConsumer.cs`, `MessageSerializer.cs`, `EventDelivery.cs` and `BatchSubscription.cs`.

The consumer checks a message in this order before any handler runs:

1. The wire profile reads the headers within `EnvelopeLimits` (F3). A failure is `InvalidEnvelope`.
2. The payload size: `MessageSerializerOptions.MaxPayloadBytes`, 1 MiB by default, checked before the contract lookup and before decoding. A larger payload is refused as `Oversize` and quarantined without the payload. The transport has already read the whole message into memory; only the broker's own size limit bounds that.
3. The contract allowlist: the `type` and version must name a registered contract, and that registration selects the decoder. Nothing on the wire names a .NET type. Anything else is `UnknownContract`.
4. The content type, then the expiry, then, for an encrypted message, the key and authentication, then decoding.

For a plaintext message the writer chooses:

- which registered contract is decoded, and the payload, within the size limit;
- the tenant. The consumer host runs each received event in its own DI scope as a `Workload` caller with service ID `consumer:{name}` and the tenant from the envelope (`EventDelivery.cs`; tests `Event_handler_runs_as_a_workload_caller_inside_the_consumer_transaction` and `Event_handler_sees_the_tenant_of_the_message`). Nothing checks that tenant against an allowed scope (F14). The inbox record, the messages the handler stages and its idempotency receipts carry it;
- the message ID, which is the inbox key per tenant and consumer. With the default dedupe strategy, a forged message that arrives first with a real message's ID and tenant makes the real one a duplicate (same payload, skipped) or an `IdConflict` (different payload, refused);
- the expiry, ordering key, subject, correlation and causation IDs, business key (inherited by staged messages), origin subject (carried for audit, not an access input), propagated headers and trace context;
- on Service Bus, a higher delivery count (F4).

The writer does not choose the caller kind, which is always `Workload`, or a user identity, and cannot name a .NET type.

Which checks a handler then gets:

- An event handler runs through its event route, so the access guard applies with that caller. `Workload` is in the default `Callers` of `[Access]`, and the caller carries no claims, so a policy that needs a claim denies it. A denial is an exception like any handler failure: the default failure policy retries it and then rejects it as `RetriesExhausted`.
- A batch handler (`IBatchHandler<T>`) of a `SubscribeBatch` subscription gets the same caller and the same guard, checked once per batch (F19). A denial is handled as above.
- A delegate passed to `MessageConsumer.Handle` or `HandleBatch` runs with no caller set by Sinew and no access check.

For an encrypted message the writer cannot read or change the payload, and cannot change the message ID, contract, tenant or key ID without the message failing authentication (`DecryptFailed`). It can still drop, delay and resend captured messages, and change or remove every other header. The expiry is bound too from scheme version 2, so changing or removing it fails authentication; a scheme version 1 message, written by a build before `1.0.0-rc.2`, has an unbound expiry (F11, F17).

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
| F1 | Quarantine list, get, resolve and replay have no tenant scoping and no caller check. The `actor` is a caller-supplied string, so the audit field is unauthenticated (`QuarantineService.cs`, `PostgreSqlMessageStore.cs`) | High | Medium (High once multi-tenant is used) | Accepted, documented (owner, 2026-12-07). `QuarantineService` is an operator-only API with no authorization; the host must protect it. See the [quarantine guide](../guide/durability/quarantine.md). `QuarantineQuery.Tenant` is an optional listing filter, not an access check; `GetAsync`, `ReplayAsync` and `DiscardAsync` act on any ID. Since 2026-12-09 `MapSinewQuarantine` ([ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md)) gives hosts a ready endpoint that cannot be mapped without a named authorization policy and records the caller's verified `sub` (or `ClaimTypes.NameIdentifier` when there is no `sub`) as the actor, so the actor is authenticated there. Since 7f350a1 each endpoint checks the policy again itself, so `AllowAnonymous` on an enclosing route group no longer opens them, and mapping fails at startup when authorization is not registered (`AllowAnonymous_on_an_enclosing_group_does_not_open_the_endpoints`). It still has no tenant scoping: an operator who passes the policy sees every tenant. Tested in `QuarantineEndpointTests`; not tested behind a real identity provider |
| F2 | The HTTP caller kind is derived by a heuristic. A non-Entra service token that carries `sub` can be classified as User (`HttpCaller.cs`) | Medium | Medium | Accepted, documented (owner, 2026-12-07). `EntraAppOnly` handles app-only tokens correctly. For any other identity provider the rule is fixed: a token with a `sub` claim and no `idtyp=app` claim is a User; anything else is a Service, identified by `client_id`, `azp`, `appid` or `sub`. `HttpCaller` is internal, so there is no public mapper. The endpoint helper sets the caller from the validated token. It does not replace a caller set earlier in the request scope: if middleware set a different caller, `ICallerContextAccessor.Set` throws and the request fails with a server error, and on a request with no usable token the helper sets nothing, so a caller set earlier stays and the dispatch runs as it (`MessageEndpoint.cs`, `CallerContextAccessor.cs`; no test covers either case). An adopter whose provider issues service tokens with `sub` has to add an `idtyp=app` claim to them (for example in an authentication handler or claims transformation); a public hook may follow in 1.1. See [HTTP guide](../guide/http.md) |
| F3 | Envelope headers and attribute values have no explicit size limit in the parser; only the transport limit bounds them (`EnvelopeFormat.cs`) | Medium | Low | Fixed for received headers in both wire profiles: `EnvelopeLimits` (256 headers, 256-character names, 8192-character values by default) in `CloudEventsHeaders.TryRead`, tests in `EnvelopeLimitsTests`, and since 7f350a1 the same limits in the plain-properties profile of `Sinew.Interop` (`PlainPropertiesOptions.Limits`, `PlainPropertiesProfileTests`). A refusal repeats a received value only when it is at most 100 printable ASCII characters, otherwise only its length (`WireText.cs`). Not covered: the stored form read by the relay (written by Sinew, read from its own store), a sender that stages a header over the limit (the receiver quarantines it), and JSON depth |
| F4 | On Service Bus, sender-controlled application properties in the reserved namespace can influence the delivery count and native id read by the mapping (`ServiceBusMessageMapping.cs`) | Medium | Low | Partly fixed in 7f350a1. `sinew.redeliveries` is added to the broker's delivery count only when it is a positive `int`, and the sum is capped at `int.MaxValue` (`TotalDeliveries`, `Total_deliveries_add_only_a_positive_whole_number_of_earlier_deliveries`). A sender can still raise the count, so a failing message reaches the delivery limit and is rejected sooner; it can no longer lower the count to buy more retries or overflow it. `sinew.origin-message-id` still sets the native message ID, which gives a sender nothing more than the Service Bus message ID it already chooses. Not verified against a live broker |
| F5 | `SagaState.Id` and `SagaState.Version` have public setters; the runtime reads `Id` when it saves the record and builds the timeout message, so a handler that assigns it moves where the saga is saved (`Sagas/Saga.cs`, API review B5) | High | Low (handler code is trusted, but it is a footgun) | Fixed: both setters are now `internal`, with a test (`SagaStateShapeTests`) |
| F6 | Exception messages from the idempotency executor include the correlation and receipt keys | Medium | Low | Fixed: the receipt and saga store exceptions, `SagaNotFoundException` and the saga host rejection name lengths, not values (`KeysInExceptionMessagesTests` in the messaging, PostgreSQL and EF Core test projects). The first fix missed the version-conflict text of the PostgreSQL and EF Core stores and `SagaNotFoundException`, which the consumer logs on every retry; both now name the length. `SagaConflictException.Key`, `SagaNotFoundException.Key` and the `ReceiptKey` and `SagaKey` structs still hold the values, and a record struct prints them in `ToString`, so do not log those objects |
| F7 | Idempotency results (the stored return value of a handler) are not encrypted, even when the message was | High | Medium for adopters whose handlers return personal data | Accepted, documented (owner, 2026-12-07). Results are stored as returned. Encrypt inside the work function or return no personal data. See the [idempotency guide](../guide/durability/idempotency.md). An opt-in result protector may follow after 1.0 |
| F8 | `MessageKey` is never zeroed; the plaintext data key lives until garbage collection (`Encryption/MessageKey.cs`) | High | Low | Open. .NET gives no reliable way to guarantee erasure. Zeroing on dispose was looked at and not done: `MessageKey` is a class that providers hand to every caller and the Key Vault cache keeps for its lifetime, nothing owns it exclusively, and a key zeroed while a send or receive still holds it would encrypt or fail under an all-zero key. Doing it safely needs a decision on key lifetime (leases or reference counts on `IMessageKeyProvider`, which is public API). The base64 text in configuration and the copy inside `AesGcm` would remain either way |
| F9 | `dotnet sinew` runs `dotnet build` when the target is a `.csproj` (`TargetResolver.cs`). That executes the project's build, including analyzers and MSBuild targets. Pointing it at an untrusted project is code execution | High | Medium for the tool, none for the library | Accepted, documented (owner, 2026-12-07). Documented in the [diagnostics guide](../guide/diagnostics.md). The tool prints a one-line notice to standard error before it builds a project and its help text states the risk |
| F10 | The route manifest is metadata read from an assembly; any assembly can contain a forged manifest (`AssemblyRouteReader.cs`). It is a description, not a proof of what runs | High | Low | Open. The CLI should not be treated as an authorization source |
| F11 | Retention deletes inbox dedupe rows when `RetentionOptions.Inbox` is set. A message delivered again after that window is accepted as new | High | Medium by design | Open. A documented trade-off ([ADR M14](../adr/M14-retention-and-receiver-supervision.md)); the threat is a broker that redelivers late or an attacker who holds an old message. The control is message expiry: `StageOptions.ExpiresIn` sets the `expiresat` attribute, and the receiver refuses an expired message as `Expired`, on replay too. On a plaintext message the expiry is a broker header, which anyone who can write to the broker can change or remove, like any other header. On an encrypted message written with scheme version 2 it is in the associated data (`PayloadAad.cs`; [ADR M6](../adr/M6-message-encryption.md), decision 5), so changing or removing it fails authentication. See F17 |
| F12 | `EnsureAsync` creates schema, so the role that calls it needs DDL rights. Running it with the application's runtime role gives that role more power than it needs | High | Low | Documented, not enforced. The guide [create the database and tables](../guide/stores/first-start.md) runs it from a deployment step with a migration role, and a test runs `samples/OutboxShop` with a role that has no DDL rights (`OutboxShopSampleTests.cs`, PostgreSQL). Nothing stops a service that calls it with its own role |
| F13 | Closed-source Microsoft packages in the dependency graph (CodeCoverage, SNI.runtime, NativeInterop) are test-only and closed source, so they fall under the rule's exception for test-only Microsoft tooling; DispatchR has no licence metadata in its nuspec | High | Medium (release blocker for the licence rule) | Accepted (owner, 2026-12-07) as test-only Microsoft tooling, which the reworded licence rule allows with a justification; DispatchR is benchmarks only. See [dependency licences](dependency-licences.md) |
| F14 | Not implemented, only designed: JWS-signed envelopes, per-tenant keys, tenant allowed-scope, multi-tenancy, an `IAuditSink` | High | n/a | Open. The design page describes them; the code does not have them |
| F15 | Clock skew between hosts is reported but not corrected. Every lease, claim and due decision uses the calling host's `TimeProvider`, and the store passes the time to SQL as a parameter, so the database clock is not the referee. A relay whose clock is ahead by more than a lease's remaining life can take a live lease and send a row twice (the inbox absorbs the duplicate); scheduled messages are early or late by the skew | High | Low to Medium | Accepted, documented (owner, 2026-12-07). Keep host skew at or below one sixth of `LeaseTtl` (5 s with the default 30 s). See [clock skew tolerance](../guide/operations/failure-behaviour.md#clock-skew-tolerance). Since 2026-12-23 the host measures its skew against the database, logs a warning and degrades the relay check |
| F16 | A consumer without a message store cannot claim a quarantine record in the handler's transaction, so a replay and a discard or second replay of the same record can both take effect (`QuarantineService.cs`, `MessageConsumer.cs`) | High | Low | Accepted for 1.0 (owner, 2026-12-10): [decisions](#decisions-for-10), item A |
| F17 | The expiry of an encrypted message was not authenticated (`PayloadAad.cs`), so a writer to the broker could change or remove it | High | Medium | Fixed (owner decision 2026-12-10): scheme version 2 binds the expiry. A receiver still reads scheme version 1, whose expiry is not bound: [decisions](#decisions-for-10), item B |
| F18 | An HTTP request that repeated an idempotency key got the stored response without a dispatch, so Sinew's access guard did not run for it (`MessageEndpoint.cs`) | High | Low | Fixed (owner decision 2026-12-10): a replay runs the route's access steps before the stored response is sent: [decisions](#decisions-for-10), item C |
| F19 | A batch handler did not go through the access guard. The consumer host set the `Workload` caller and called `IBatchHandler<T>` directly, so `[Access]` on the contract type, which a single delivery of the same event checks through its event route, was not checked for a batch | High | Low | Fixed 2026-12-23: the host reads `[Access]` from the contract and runs the gate once per batch, before the handler (`BatchSubscription.cs`; `tests/Sinew.Messaging.Tests/Batching/BatchAccessTests.cs`). `1.0.0` has the defect |

| F20 | A Service Bus message whose AMQP body is not binary data threw in the receive loop. The loop ended, and nothing reported or replaced the receiver (`ServiceBusMessageMapping.cs`) | High | High | Fixed 2026-12-25: such a message is dead-lettered with a reason, and the receiver reports a loop that dies, so the host replaces it (`HostileMessageTests`) |
| F21 | A Storage Queues frame with an unpaired surrogate escape in its headers threw in the receive loop, again on every redelivery (`MessageFrame.cs`) | High | Medium | Fixed 2026-12-25 (`MessageFrameTests`) |
| F22 | A converter that threw anything but `JsonException` on a payload escaped decoding. The message was retried instead of refused, and one bad message failed a whole batch (`MessageSerializer.cs`) | High | Medium | Fixed 2026-12-25: refused as `DecodeFailed` (`UndecodablePayloadTests`) |
| F23 | A saga did not go through the access guard, as F19 for batches (`SagaHost.cs`) | High | Medium | Fixed 2026-12-25 for `SubscribeSagas` and the timeouts it receives (`SagaAccessTests`). A `SagaHost` created by hand checks nothing |
| F24 | The plain-properties profile passed the tenant, source, type and pointer of a message on unchecked, control characters and any length included (`PlainPropertiesProfile.cs`) | High | Medium | Fixed 2026-12-25: the consumer checks the header any profile returns (`ReceivedHeaderCheckTests`) |
| F25 | Most denials were not logged or counted, although this page said they were | High | Medium | Fixed 2026-12-25: event 4 and `sinew.access.denied` (`AccessDenialAuditTests`, `SecurityHardeningTests`) |
| F26 | A failed or refused replay or discard did not name the operator | High | Low | Fixed 2026-12-25: events 211, 213, 214, 216 and 217 (`OperatorAuditTests`) |
| F27 | With cookie sign-in, another site could make an operator's browser replay or discard a quarantined message (`QuarantineEndpoints.cs`) | High | Low to Medium | Fixed 2026-12-25: refused by `Sec-Fetch-Site`. A browser that does not send that header is not covered, and neither are routes the adopter maps |
| F28 | An assembly given to the tool could name a reference with path separators and make the tool read a file elsewhere, and a planted `dotnet` in the current directory could run (`AssemblyRouteReader.cs`, `ProcessDotNetHost.cs`) | High | Medium for the tool | Fixed 2026-12-25 (`DotNetPathTests` and the reader's tests) |
| F29 | `WithIdempotency(requireKey: true)` was not applied when middleware had set the caller (`MessageEndpoint.cs`) | High | Low to Medium | Fixed 2026-12-25 (`SecurityHardeningTests`) |
| F30 | The user ID, and so the scope of an idempotency receipt, is the `sub` claim without its issuer. Two issuers that give out one `sub` share receipts | High | Low (needs several issuers) | Open, documented. Adding the issuer to the receipt scope would make a retry across the upgrade run twice |
| F31 | Duplicate detection compares payloads by XxHash128, which is not collision resistant. A publisher can make two payloads that count as one | Medium | Low (needs the right to publish) | Open, documented |

### Fixed on this branch

- F5: `SagaState.Id` and `SagaState.Version` setters are `internal`. The runtime assigns both after loading, so only the framework sets them. The change is to an unshipped API, so it costs nothing now. Test: `tests/Sinew.Messaging.Tests/Checkout/SagaStateShapeTests.cs`.

## Components

### 1. Envelope and wire profiles

Assets: AS3, AS2, AS6. Attacker: anyone who can publish to a topic or queue the service reads.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S | Message claims a source or type it does not have | Contract allowlist: type must match a registered contract; id and source go through `IdRules.cs`. `EnvelopeFormatTests.cs`, `MessageSerializerTests.cs`, golden files in `tests/Sinew.Messaging.Tests/Golden/` | `source` is a claim, not an identity. No origin proof until signed envelopes exist (F14). Not verified for a hostile publisher on a shared topic |
| T | Header or payload altered in transit | Encrypted contracts (envelope v2) bind the message ID, contract name and version, tenant, key ID, algorithm and scheme version as AAD, so changing one of them fails authentication; so does changing the expiry from scheme version 2. `tests/Sinew.Messaging.Tests/Encryption/*` | Other headers are not bound, nor is the expiry in scheme version 1 (F11, F17). Plaintext contracts have no integrity check beyond the transport; see [Broker trust](#broker-trust) |
| T | Malformed envelope crashes the consumer | Parser rejects with a reason and the message is quarantined or dead-lettered, not thrown to the host. `EnvelopeFormatTests.cs` | F3: header limits apply to both received profiles; the stored form read by the relay is not limited |
| T | A sender writes line breaks or long text into logs, quarantine descriptions and the operator API through a value the receiver refuses | A refusal repeats a received value (contract name, content type, envelope version) only when it is at most 100 printable ASCII characters, otherwise only its length (`WireText.cs`; tests in `CloudEventsHeadersTests` and `MessageSerializerTests`) | Covers Sinew's refusal text only; a handler's own exception messages are the adopter's |
| D | Oversized or deeply nested payload | A payload over `MessageSerializerOptions.MaxPayloadBytes` (1 MiB by default) is refused as `Oversize` before the contract lookup and decoding, and quarantined without the payload (`A_message_over_the_receive_limit_is_quarantined_with_its_size_but_not_its_payload`) | The transport has already read the message into memory; the broker's limit bounds that. F3. No depth limit set by Sinew; System.Text.Json default depth applies. Not verified |
| E | A message type not in the allowlist reaches a handler | The serializer rejects unknown types (`UnknownContract`) before decoding | Registered contracts only; a registered but dangerous contract is the adopter's decision |

### 2. Access Gate and caller kinds

Assets: AS1. Attacker: an unauthenticated or under-privileged caller, or a message with no caller.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S | Caller identity forged inside the process | The Gate reads the caller from the ambient accessor; the HTTP layer builds it from the validated principal (`HttpCaller.cs`). `UseSinewCaller()` uses the same code for controllers and hand-written endpoints, sets nothing for an unauthenticated request, and runs after authorization wherever it is registered (`SinewCallerTests.cs`) | F2: kind classification is a heuristic for non-Entra tokens |
| E | A route runs for a caller it was not meant for | The Gate denies a dispatch with no caller context, a caller kind not in `Callers`, a named policy with no evaluator, and a policy that does not allow; the ASP.NET Core evaluator denies an unknown policy or a failing policy store and logs it (`Gate.cs`; `tests/Sinew.Tests/AccessTests.cs`, `Unknown_policy_is_denied_and_logged` in `PolicyEvaluatorTests.cs`). `MapCommand` and `MapQuery` refuse at startup to map a route without `[Access]` or without a `User` or `Service` caller kind (`RouteChecks.cs`) | Not deny by default: a route without `[Access]` runs for any caller context of any kind, so with `UseSinewCaller()` a controller that dispatches one exposes it to every authenticated user (documented in the HTTP guide), and `[Access]` without `Policy` checks the kind only. The Gate trusts whatever `ICallerContextAccessor.Set` was given. Not applied to a delegate wired by hand on `MessageConsumer`. Report-only mode lets denied calls through by design and counts them (`sinew.entra.app_only.denied`, `sinew.mode`); leaving it on is a configuration error. Not verified in production |
| E | An event handler runs with a stronger caller than the sender had | The consumer host runs each received event as a `Workload` caller with service ID `consumer:{name}` and the envelope's tenant (`EventDelivery.cs`); the envelope's origin subject is not an access input | The tenant comes from the envelope unchecked (F14). See [Broker trust](#broker-trust) |
| R | A denial cannot be traced | Every denial by the gate, by a resource authorizer and by the HTTP adapter is logged (event 4, with route, caller kind and reason) and counted (`sinew.access.denied`) (`AccessDenialAuditTests.cs`) | The log has no user ID. No `IAuditSink` (F14); logs are the only record |
| E | Background code runs as the system without anyone noticing | There is no default system caller: a scope without a caller is denied. `CreateSystemScope(reason)` needs a reason and logs it to `Sinew.Audit` (`SystemScopeTests.cs`) | Any code in the process can create a system scope, also inside a request. `ICallerContextAccessor.Set` with `CallerContext.System` logs nothing. A host can filter the category out |

### 3. Entra app-only tokens (ASP.NET Core)

Assets: AS1. Attacker: a holder of a token for another application in the same tenant.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| S, E | Another application's token is accepted | Allowlist of application ids, matched after copying into a `HashSet` at build time; a token outside the list yields no caller and is counted and logged. `EntraAppOnlyTests.cs` | Allowlist is only as good as the adopter's list. Not verified against a live Entra tenant |
| S | A token without `azp` or `appid` skips the allowlist | Such a token is not an Entra access token (every access token has one), so it is not app-only and keeps the ordinary mapping, a `User` if it has a subject. The ID token of a user who signed in through a cookie is one. `EntraAppOnlyTests.cs` | Another issuer's service token without a client claim becomes a `User`, as in F2. Use the option only where Entra is the only issuer |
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
| T | Two relays send the same row | Fence tokens on claim; stale holders cannot complete (`OutboxRelay.cs`, store conformance kit in `src/Sinew.Testing.Conformance`). Since 6f3700e the relay renews its shard lease before each destination's batch and stops the claim when renewal fails, and cancels a send that takes longer than half of `RelayOptions.LeaseTtl`, releasing its rows (`OutboxRelayTests.cs`) | Delivery is at least once; consumers dedupe through the inbox. Host clock skew can make a duplicate send possible (F15) |
| T | Settling one tenant's row marks another tenant's row sent, so it is never sent | Since bf20f46 the relay marks and releases the rows it claimed by their sequence, which is unique, and fails the cycle when a store reports more rows than it gave (`IMessageStore.MarkSentAsync` and `ReleaseOutboxAsync` overloads that take the claimed rows; conformance cases CK-S24 and CK-S25) | A custom store that implements only the older overloads, which match by message ID and fence, keeps the weakness: the new overloads' default implementations forward to them. Only caller-chosen message IDs (`StageOptions.MessageId`) can collide this way |
| T | Duplicate message processed twice | Inbox dedupe by message id and consumer (`IdempotentExecutor.cs`, conformance tests) | F11: after retention the dedupe row is gone |
| I | Another tenant reads rows | The outbox table has a `tenant` column in its unique key and the idempotency receipt key includes the tenant (`PostgreSqlSchema.cs`, `IdempotentExecutor.cs`) | Quarantine has no tenant filter (F1); multi-tenancy as a feature is design only (F14). Not verified for the other tables |
| D | Poison message blocks the queue | Delivery limit, then quarantine; relay backoff | Capacity of the quarantine table is the adopter's concern |
| E | Runtime role has DDL rights | None in code | F12 |

### 6. Quarantine and replay

Assets: AS3, AS5. Attacker: anyone with access to the quarantine API; an insider replaying messages.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| E | Unauthorised replay or discard | Resolve is guarded by status in the SQL (`WHERE quarantine_id = @id AND status = 0`), so a record is resolved once. Since 7f350a1 a replay claims its record in the transaction that runs the handler: a discard or replay that resolves the record first makes it return `NotActive` without running the handler, and one that comes while it runs does not resolve the record (`QuarantineServiceTests`) | F1: `QuarantineService` has no caller check and no tenant filter. Through `MapSinewQuarantine` the caller must pass the named policy, checked by the endpoint itself as well, and the actor is the verified subject; there is still no tenant filter. A consumer without a message store cannot claim this way (F16) |
| R | Who replayed what | A replay that succeeds or a discard writes the status, `resolved_by` (the actor), `resolved_at` and, for a discard, `resolution_note` on the record, and logs the actor (events 210, 212 and, for a released outbox row, 215). `MapSinewQuarantine` takes the actor from the `sub` claim, or `ClaimTypes.NameIdentifier` when there is none, and answers 403 when neither is present | The record keeps only the first resolve. A replay that still fails changes nothing on the record and is only logged (event 211). The note is not logged. Calling the service directly still takes a free string (F1). A database writer can change the record, and `RetentionOptions.ResolvedQuarantine` deletes resolved records. For a consumer without a store the record can say `Discarded` while the handler ran (F16) |
| T | Stored payload altered | Payload is stored as the original bytes, encrypted if the contract is | A database writer can alter plaintext payloads |
| I | The CLI or an endpoint leaks a payload or the token | The list and read responses carry no payload or envelope, and listings do not read them from the store (`QuarantineQuery.IncludeEnvelopeAndPayload`; `QuarantineEndpointTests`). The tool takes the token only from an environment variable, refuses it over http to a remote host and does not follow redirects (`QuarantineCommandTests`) | A proxy that logs headers; the policy the adopter writes |
| T | A damaged outbox row, which someone with write access to the table can make, is parked instead of blocking its shard, so the later messages of its key go out without it | Off by default (`RelayOptions.UnreadableRows`). The row is kept whole, and event 106 and `sinew.relay.rows.quarantined` report it. A release refuses an envelope that names another message ID or tenant than the row (`OutboxQuarantineReleaseTests`) | A database writer can also delete the row or change a record and wait for its release; assumption 2 trusts that role |
| I | Quarantine holds plaintext of failed messages | Encrypted contracts stay encrypted at rest. A message refused as `Oversize` is stored without its payload. `The_stored_outbox_row_holds_no_plaintext_*` and the PostgreSQL raw-byte tests | Plaintext contracts are stored in the clear |

### 7. Encryption and Key Vault

Assets: AS2, AS4. Attacker: someone with read access to the broker or the store; a compromised key store.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| I | Plaintext at rest or on the wire | AES-256-GCM per message; v2 envelope; no plaintext fallback when the key store is down (`SerializeAsync_fails_when_Key_Vault_is_down_and_never_produces_a_plaintext_message`) | Metadata (type, ids, sizes, timing) is not encrypted |
| I | A contract that must be encrypted is registered without `encrypt: true` in one service, so that service sends it in plaintext or accepts it | `[Encrypted]` on the type holds on every registration path and cannot be switched off by the registration (`EncryptedAttributeTests`). SNW0601 warns when a message that leaves the process has a `[PersonalData]` property and is not `[Encrypted]` | A type marked with neither attribute is only as safe as each registration. SNW0601 is a warning and sees only marked properties. A marked property used as business key, tenant or ordering key is readable in the envelope |
| T | Ciphertext or header swapped between messages | AAD binds the key ID, algorithm, scheme version, message ID, contract name and version, tenant and, from scheme version 2, the expiry (`src/Sinew.Messaging/Encryption/PayloadAad.cs`). `tests/Sinew.Messaging.Tests/Encryption/*`, including `PayloadAadTests.cs` | Not bound: ordering key, subject, source, time, correlation and causation IDs, business key, origin subject and propagated headers, and the expiry of a scheme version 1 message (F17) |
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
| T | Reserved properties set by a sender | Mapping reads known names only; `sinew.redeliveries` can only add deliveries, capped at `int.MaxValue` | F4: a sender can still raise the count |
| D | Redelivery storm | Delivery count and quarantine; settlement tests in `tests/Sinew.Interop.Tests/BrokerSettlementTests.cs` | Not verified against a live broker |
| T | Storage Queue frame malformed | `MessageFrame.cs` has a format byte and a length prefix for the headers, and a frame that cannot be read is hidden and logged (`MessageFrameTests`) | Such a message is logged at every sighting and not counted; an operator has to delete it |

### 10. Idempotency receipts, retention and scheduling

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | Same key reused with a different request | Receipt key is tenant + scope + caller key, and a repeat with another request hash is `RequestMismatch` (`IdempotentExecutor.cs`) | The caller computes the hash; a reviewer should check it covers the whole request (`IdempotencyKey.cs`) |
| I | Stored results read by others | Results sit in the store table. Over HTTP the receipt scope is the route, caller kind, user or service ID and acting-for (`IdempotencyKey.Scope`), plus the tenant (`IdempotentExecutor.cs`), and a request without a caller never reaches a receipt | F7 |
| E | A repeated HTTP idempotency key skips the access check | A replay runs the route's access steps before the stored response is sent (F18) | F30 |
| I | Keys in exceptions | Messages give lengths only | F6: the key objects still print their values if logged whole |
| T | Replay after retention | Message expiry, bound into the AAD of an encrypted message from scheme version 2 | F11: on a plaintext message, and an encrypted one of scheme version 1, the expiry is not authenticated (F17) |

### 11. Sagas

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | Concurrent updates | The stored record carries a version, and the runtime takes it from the record, not from handler code (`SagaHost.cs`) | Optimistic-concurrency behaviour is in the store conformance kit; I did not re-read it for this page (not verified) |
| E | A message starts or continues a saga its sender may not reach | `SubscribeSagas` checks `[Access]` on the contract as a `Workload` caller (`SagaAccessTests.cs`) | F23: a `SagaHost` created by hand checks nothing |
| D | Timeout storm | Timeout is a message through the normal pipeline | Not verified under load |

### Claim check

Assets: AS2, AS3, AS6. Attacker: someone who can publish to the broker, or read or write the container.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| T | The stored payload is changed | Length and SHA-256 are compared with the reference (`ClaimCheckReference.cs`, `tests/Sinew.Messaging.Tests/ClaimCheck/`) | Someone who can also publish controls the reference. Only encryption authenticates the content |
| E | A forged reference makes the receiver call another host | The reference has no address; the receiver uses its own container | It can name any payload in that container, which a publisher who knows its hash already knows |
| D | A reference to a huge payload | The length is checked against `MaxPayloadBytes` before the fetch, and the read stops at that length | Memory is the limit times the concurrency |
| I | Payloads read in the container | Encrypted contracts are stored as ciphertext | Other contracts are in clear until the adopter's lifecycle rule deletes them |

### Event Hubs transport and Cosmos DB store

Added 2026-12-25 with [ADR M20](../adr/M20-azure-event-hubs-transport.md) and [ADR M21](../adr/M21-cosmos-db-store.md). Checked by reading the code and by tests on the emulators, which check no roles.

| STRIDE | Threat | Mitigation | Residual risk |
|---|---|---|---|
| D | A publisher writes an event that cannot be read, to stop a partition | It is logged, counted and skipped; reading it never throws | None known |
| T | A publisher sets headers of the transport | Names that start with `sinew.` are dropped on receipt and refused on send | None known |
| D | An event keeps failing, to hold a partition back | At most `MaxUnsettledEvents` events pass it, then the partition waits | Limit the attempts and turn on the quarantine |
| T | Someone who can write to the checkpoint container moves a position forward | Nothing: the SDK trusts the container | Events are missed. Give the container to the consumers only |
| I | A key or a shared access signature ends up in configuration | Both packages sign in with Entra ID and refuse an address with more than a host or a container, without repeating it | The overloads that take a client accept what you build |
| E | A value from a message changes a Cosmos DB query | Values are parameters. The conditions of patches, which cannot have any, hold numbers and the store's own time only | None known |
| T | A tenant or message ID breaks a document ID, or two of them collide | The ID is a SHA-256 over parts with their lengths | None known |
| T | The account is set up so that two regions, or a stale read, handle a message twice | The host does not start | A change of the account after the start is not seen |
| I | Data at rest | Payloads that are not encrypted are readable in the event hub until its retention ends, and in the Cosmos DB container | Use `[Encrypted]` |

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

## Decisions for 1.0

Three behaviours found in the review of 2026-12-10 that the code did not settle. The owner decided each on 2026-12-10.

### A. Replay and discard on a consumer without a message store (F16)

**Decision: accepted for 1.0.** Handlers of a store-less consumer already have to tolerate running twice, and event 214 records the disagreement. Use a message store where the quarantine record must match what ran.

Facts. A replay claims its quarantine record in the transaction that runs the handler, so a discard or a second replay cannot take effect as well. A consumer with `UseMessageStore = false` opens no transaction, so it cannot claim. `QuarantineService.ReplayAsync` reads the record as active, runs the handler, and then resolves the record in a transaction of its own. If a discard or another replay resolves the record in between, that resolve fails, the service logs event 214 (`ResolvedDuringReplay`) and still returns `Handled`. Such a consumer cannot quarantine messages itself (`QuarantineRejected` needs a store), so this applies to records that exist under its consumer name, for example from before it was made store-less.

Impact. Two replays at once can both run the handler. A discard that wins leaves the record `Discarded`, with that operator as `resolved_by`, although the handler ran for another operator. Handlers of a store-less consumer must already tolerate running more than once, so the effect is a record and an operator view that disagree with what ran. Event 214 is the only trace.

### B. The expiry of an encrypted message is not authenticated (F11, F17)

**Decision: fixed before 1.0, in `1.0.0-rc.2`.** Scheme version 2 adds the expiry to the associated data: a presence byte, then the expiry in UTC ticks (8 bytes, big endian). Senders write version 2. Receivers read versions 1 and 2, so a message staged by an earlier build is still read; its expiry stays unbound. The scheme version is itself in the associated data, so a version 2 message relabelled as version 1 to drop the expiry fails authentication (`DecryptFailed`). A build before `1.0.0-rc.2` reads only version 1 and refuses version 2 as `InvalidEnvelope`, so receivers are upgraded before senders.

Facts before the fix. The associated data of an encrypted message was the key ID, algorithm, scheme version, message ID, contract name and version, and tenant (`PayloadAad.cs`). The expiry (`expiresat`) was not in it, as [ADR M6](../adr/M6-message-encryption.md) decision 5 stated. The receiver checks the expiry before the key lookup and authentication (`MessageSerializer.cs`). When `RetentionOptions.Inbox` is set, inbox records older than the window are deleted, and the expiry is then the only check that refuses an old message.

Impact before the fix. Whoever can rewrite broker headers could change or remove the expiry of an encrypted message without the message failing authentication. With the expiry removed, a captured message sent again after the inbox window is handled as new. For encrypted contracts the control F11 relies on therefore holds only as far as the broker's access control stops others from writing. Binding the expiry later changes the associated data and needs a new scheme version (`sinewencver`); a receiver that knows only version 1 refuses such a message as `InvalidEnvelope`.

### C. A repeated HTTP idempotency key returns the stored response without the access guard (F18)

**Decision: fixed before 1.0, in `1.0.0-rc.2`.** Before it sends a stored response, the endpoint runs the access steps of the route as a dispatch would: admission, the caller, the caller kinds, the `[Access]` policy and any `IResourceAuthorizer` (`MessageEndpoint.cs`, `IAccessCheck`). A caller who lost access gets the denial instead. Validation, behaviors and the handler still do not run, because the request matches the one that ran.

Facts before the fix. On a route mapped with `WithIdempotency()`, a request that repeats an `Idempotency-Key` whose first request succeeded gets the stored response, with the header `Idempotent-Replayed: true`, without a dispatch (`MessageEndpoint.cs`, the `IdempotencyStatus.Replayed` case). Sinew's access guard (the `[Access]` policy and caller kinds), validation, behaviors and the handler do not run for it. Authorization that the host puts on the endpoint, such as `RequireAuthorization`, still runs, because ASP.NET Core applies it before the endpoint. A request without a caller never reaches the receipt. The receipt is scoped to the route and the caller: caller kind, user or service ID, and acting-for (`IdempotencyKey.Scope`), plus the tenant (`IdempotentExecutor.cs`), so another caller cannot read it. A repeat with a different request body is refused with 409. Only a successful response is stored. The receipt is kept for `IdempotencyOptions.DefaultWindow`, 24 hours by default, or the window given to `WithIdempotency`.

Impact before the fix. A caller whose access was revoked, or who presents a down-scoped token with the same subject, could fetch its own stored success again within the window. Nothing runs again, so there are no new side effects.

## What an independent reviewer should look at first

1. Encryption: the AAD field list, nonce generation, key rotation and what happens to old keys (section 7).
2. Quarantine and replay authorization (F1): the endpoints of ADR M16, the policy requirement, the actor from `sub`, the bound on request bodies.
3. Every string-built SQL statement in both stores (section 5).
4. The caller mapping for non-Entra identity providers (F2).
5. Release pipeline: permissions on each job, `attest` before `publish`, and tag protection (section 12).
6. Whether "contract allowlist plus broker authorization" is enough without signed envelopes for a shared topic.

## What this page did not do

- No fuzzing, no penetration test, no dynamic analysis. The dependency checks are those CI already runs: dependency review on pull requests, which fails on a high-severity advisory, and `build/check-vulnerable-packages.sh`, which fails on any known vulnerability on nuget.org in the direct or transitive graph, nightly and in the release before anything is attested.
- No test against live Service Bus, Key Vault or Entra. Where a row says "not verified", only fakes exist.
- No review of the adopter's handlers or deployment.
- Not a compliance statement.
