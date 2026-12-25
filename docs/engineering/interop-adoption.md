# Adopting Sinew beside an existing messaging system

This page answers a requirements brief (gaps SG-01 to SG-16) from teams that run on an existing broker with a message contract that other systems depend on. It says whether each gap is justified, whether Sinew can support it, where it sits in the [version 1.0 plan](v1-plan.md), and what it changes. The brief's facts about the code were checked against `src/` on 2026-12-06; the results are in the "Verified today" column.

## Is the need justified?

Yes. Most real adopters are not greenfield. They have publishers and consumers that cannot change on one day, subscription filters that read broker properties by name, and workflow tools that cannot run Sinew. A framework that can only read and write its own CloudEvents format can be adopted only by teams that move everything at once, and that is a small group. Wolverine, NServiceBus and MassTransit each document custom message mapping for this reason, and the [feature-parity matrix](feature-parity.md) already lists interop mappers as a gap.

Three of the gaps change public types that cannot change after 1.0 (message and correlation identity, the wire profile, and the settlement decision). That is the strongest reason to do them now and not after the API freeze.

## Verdict per gap

"1.0" means inside version 1.0. Priority is the brief's.

| ID | Gap | Verified today | Justified | Verdict |
|---|---|---|---|---|
| SG-01 | Caller-chosen string message ID | `OutgoingEnvelope.MessageId` and `EnvelopeHeader.Id` are `Guid` | Yes: broker duplicate detection needs a business-derived ID | **1.0, first.** Changes the envelope, outbox, relay, inbox and store schemas |
| SG-02 | Opaque string correlation ID, business key | `CorrelationId` and `CausationId` are `Guid?`; no business key | Yes: free-form correlation values are the norm in existing systems | **1.0, first** |
| SG-03 | Selectable wire profile | CloudEvents is the only reader and writer; non-CloudEvents messages are always rejected | Yes: this is the core of mixed traffic and also serves migrations from other frameworks | **1.0, first.** The largest item |
| SG-04 | Contract key from properties | Contract key comes from the header through the allowlist | Yes | **1.0**, with SG-03 |
| SG-05 | Empty body rule, claim-check pointer, content type | Claim check is designed, not built; no empty-body rule | Yes for `{}` and the pointer property; the blob store is not needed to adopt | **1.0** for the rule and the pointer; the blob store is **after 1.0** |
| SG-06 | Service Bus transport on existing topology | Not built; Service Bus transport is already in the 1.0 plan | Yes | **1.0.** Adds an "existing topology" mode, startup checks and managed identity |
| SG-07 | Azure Functions isolated-worker trigger adapter | Not built; "Functions hosting" is only listed under the Azure stack | Yes: a second receiver beside a trigger is not acceptable | **1.0**, new package |
| SG-08 | Settlement with reason, description and properties | `Reject(string reason)` and `RejectAsync(reason)` carry only a reason | Yes | **1.0**, additive |
| SG-09 | Consumer without a message store | `MessageConsumer` always opens a store transaction (`MessageConsumer.cs`, `BeginTransactionAsync`) | Yes: many processors have no database | **1.0** |
| SG-10 | Failure policy that does not retry | Framework retries with back-off up to `MaxDeliveryAttempts`, then rejects | Yes: double retry is a real fault when a platform owns retry | **1.0**, folded into roadmap 0.3 |
| SG-11 | Ordered hook before settlement | No seam between "handler done" and "settled" | Yes: "complete last" is a correctness rule | **1.0**, part of the consumer host lifecycle |
| SG-12 | Direct publish without an outbox | `PublishAsync` stages in the outbox or throws | Yes for services with no transaction | **1.0** (P1). Built, not merged ([ADR M11](../adr/M11-direct-publish-and-messaging-telemetry.md), Accepted) |
| SG-13 | Telemetry carrying the correlation | Dispatch telemetry only; messaging spans are roadmap 0.7 | Yes | **1.0**, extends 0.7. Built, not merged (ADR M11); the backlog and consumer gauges are not |
| SG-14 | Entra app-only caller identity | HTTP caller kinds exist; no token-to-caller mapping for Entra | Yes | **1.0**, in `Sinew.AspNetCore`. Built, not merged (ADR M11); tested with simulated claims, not a real Entra token |
| SG-15 | Encryption, Key Vault, claim-check store, personal-data marking | Encryption and the Key Vault provider are already planned | Partly: pluggable encryptor and key vault yes; the claim-check blob store and personal-data marking are extras | Encryption and Key Vault **1.0**; blob claim check and `[PersonalData]` marking **after 1.0**. Encryption built ([ADR M6](../adr/M6-message-encryption.md)); Key Vault provider built, not run against a real vault ([ADR M9](../adr/M9-azure-key-vault-key-provider.md), Proposed) |
| SG-16 | Packaging and release fit | Not published; SHA-256 repository, SourceLink off | Yes | **1.0** gate. Already planned; see the risk below |

## What each change involves

**SG-01 and SG-02, string identity.** The message ID and correlation ID become strings that travel unchanged through staging, the outbox row, the relay, the transport and the inbox. A Guid stays the default (UUIDv7 for the ID). A string longer than the transport's limit is refused at staging with the limit in the message, never truncated. The business key is a name and a value, set from an attribute on a property or from publish options, copied from a handled message to the messages its handler stages, and exposed on `ConsumeContext` and as a span tag. The stores change: PostgreSQL and the new EF Core store need text identifiers where they now use `uuid`. This is cheapest now, because nothing has shipped.

**SG-03 and SG-04, wire profiles.** A profile maps an outgoing envelope to transport headers and properties, and an incoming raw message to an envelope header plus a payload and a contract key. CloudEvents stays the default profile. A configurable "plain properties" profile covers most adopters without code: names, native-plus-property writes, the subject meaning an operation, a producer name from configuration, and a stated order for resolving the message type with an error on conflict. The allowlist rule stays: an unregistered key is rejected. Contract names must allow mixed case for inbound-only contracts. A recorded-message conformance suite (see below) is the test.

**SG-05, body rules.** A profile option writes `{}` for an empty payload and reads `{}` as no payload. A claim-check pointer travels as a plain property and the writer refuses a message with both a body and a pointer. The blob store is later.

**SG-06 and SG-07, Service Bus and Functions.** Service Bus is already planned. This adds an existing-topology mode that creates nothing and checks at startup that each topic and subscription exists, failing with the entity name; managed identity only; native duplicate detection and dead-letter. The Functions adapter takes the received message and the settlement actions from the trigger, runs the pipeline once, and settles through the actions, with auto-complete off. It adds no second receiver. Open point: the Service Bus emulator may not support the management calls that the startup check needs. This has not been checked; the work will say so if the check can only run against a real namespace. Native AOT with the Functions worker is not promised, because it depends on the worker.

**SG-08 to SG-11, the consumer lifecycle.** Settlement decisions gain an optional description and property dictionary (additive, existing calls keep compiling). The consumer lifecycle becomes documented and ordered: validate, dedupe, handler, `OnSucceeded`, settle. `OnSucceeded` throwing prevents completion and runs the failure policy; `OnFailed` runs before a dead-letter or abandon; no user code runs after settlement. The failure policy becomes pluggable with three built-ins: exponential retry (the default), broker-managed (one failure-hook call, one settlement, no attempt counting), and a custom policy. A lost lock during settlement is counted and logged, not thrown. A store-less consumer opens no transaction; its only dedupe is "the handler is idempotent", and staging from it fails with a clear error. A lock that expires during `OnSucceeded` is a hazard; the consumer renews the lease while hooks run, and the docs state the limit.

**SG-12, direct publish.** A per-route or per-call mode serialises, applies the profile, sends and returns when the broker accepts, with a send failure thrown to the caller. It does not give atomicity with any database write, and the docs say so.

**SG-13 and SG-14.** Telemetry adds message ID, correlation ID, business key, producer name and delivery count as span tags, `traceparent` through a configurable broker property, and the correlation in the `ILogger` scope. The Entra option maps an app-only token (no `scp` claim, `azp` or `appid` in an allowlist) to a service caller, with a report-only mode that logs a denial, counts it and lets the call through. It reads claims from the ASP.NET Core principal and adds no new package.

## Answers to the brief's open questions

1. **Profile per route or per transport instance?** Per route, with a transport-instance default. Adopters get one profile per connection by setting the default, and a mixed topic can still use a different profile on one route.
2. **A new envelope version for string IDs?** No. Envelope version 1 has never been released, and a Guid is a valid string, so version 1 changes in place and its golden-file test is updated. After 1.0 this would need a version bump.
3. **Where does the plain-properties profile live?** In a separate `Sinew.Interop` package, with the profile interface in `Sinew.Messaging`. Core stays small, and adopters add one reference.
4. **Same ID, different payload?** A per-consumer setting: refuse (the default, which keeps today's `IdConflict` protection for random IDs) or accept and run the handler again (for deterministic IDs where a changed payload is normal). The choice is explicit so nobody gets the lax behaviour by accident.

## Effect on the version 1.0 plan

These gaps add three pieces of work and move two. They are placed before batching and partitioning because they change public types that freeze at 1.0.

- **New, in order:** (1) string identity, business key, wire profiles and body rules (SG-01 to SG-05, with `Sinew.Interop`); (2) the consumer lifecycle: store-less mode, hooks, failure policies and settlement details (SG-08 to SG-11, merged with roadmap 0.2 and 0.3); (3) Service Bus existing-topology mode and the Functions adapter (SG-06, SG-07), then direct publish, telemetry additions and the Entra option (SG-12 to SG-14).
- **After 1.0:** the blob claim-check store (built on 2026-12-25, [ADR M19](../adr/M19-claim-check.md)) and `[PersonalData]` marking. The marking was built on 2026-12-23 as a label that analyzer SNW0601 checks; redaction is not built.
- **If the schedule slips, cut in this order:** the Azure Storage Queues transport, the polish on the Aspire sample, then SG-12 direct publish. SG-01 to SG-11 are not cut; without them the adopter profile cannot use Sinew at all.

Streams already running (consumer host, EF Core store, idempotency, encryption, Storage Queues) were told that message and correlation identifiers will become strings, so they do not add new `Guid`-typed public members or `uuid` columns where text is as cheap. This avoids rework in the stores.

## Acceptance tests

An interop suite, `Sinew.Interop.Tests`, with these cases from the brief: golden messages in both directions, filter routing on the message-type property, the dead-letter contract, "complete last" ordering, one receiver under the Functions host, and a low-code consumer reading a Sinew message including the empty body. The brief asks that fixtures be **recorded from a real existing system**. Sinew cannot record them; the adopter needs to supply the recordings. Until then the suite uses clearly labelled synthetic fixtures built from the brief's example contract, and the report says that no real recording has been tested. The suite is built, with a fixtures folder and loader for recordings: see [Interop acceptance suite](../guide/messaging/interop-acceptance.md).

## What is not verified

- The Service Bus emulator's support for the management calls, and for subscription filter rules, has not been checked.
- Whether a Sinew-written message binds in a particular low-code workflow trigger is unknown until the adopter tests it.
- SourceLink does not work with the SHA-256 git object format at the time of writing (the repository uses it). A stable 1.0 on a private feed does not need SourceLink, but debugging into the packages will not have source lines. A repository with a SHA-1 object format would restore it. The owner decided on 2026-12-06 to ship 1.0 without SourceLink and keep the SHA-256 repository.
- The brief's list of what Sinew should not build (audit journals, error classification, replay from recorded state, state stores, personal-data rules, low-code workflows) is accepted. Sinew exposes the hooks above and builds none of those.
