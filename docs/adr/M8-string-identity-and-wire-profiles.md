---
title: "M8: String identity and wire profiles"
description: Decision to make message identity a string and to add wire profiles for interop.
type: design
area: messaging
verified: 0e051d9
---

# M8: String identity and wire profiles

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: unit tests, golden files, the in-memory transport and PostgreSQL. Not verified: messages recorded from a real system, a real broker.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented · **Roadmap:** item 1.6 in `docs/engineering/roadmap.md` (SG-01 to SG-05 of `docs/engineering/interop-adoption.md`) · **Scope:** `Sinew.Messaging` (envelope, serializer, stager, relay, consumer, in-memory store and transport), `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`, the conformance kit, the new `Sinew.Interop` package, `tests/Sinew.Interop.Tests`

## Context

Teams that adopt Sinew next to an existing system cannot always change the other side. Their message IDs are business-derived text, their correlation values are free-form, and the other side reads and writes plain application properties, not CloudEvents headers. Until this change the envelope, the outbox, the inbox and every store used `Guid` for the message, correlation and causation IDs, CloudEvents was the only wire format, and a message that was not CloudEvents was rejected.

These types freeze at 1.0, which is why the work comes before the other roadmap tiers. Nothing has shipped, so the cost of changing them is now the lowest it will be.

The invariants this change protects:

- **An identifier is never altered.** It is stored, sent and compared as the text the caller gave. A value that does not fit is refused where the caller can handle it, never truncated or normalised.
- **A message that cannot be sent is refused at staging, not retried for ever.** The relay would otherwise fail on the same row every cycle and block its shard (the oversize case in [ADR M7](M7-azure-storage-queues.md) decision 2).
- **The allowlist still decides what is parsed.** A wire profile finds the contract key; it does not widen what a service accepts.

## Decisions

### 1. IDs are strings of 1 to 128 characters

| # | Option | Verdict |
|---|---|---|
| A | Keep `Guid`, add a string alias that maps by hash | Rejected: two IDs would collide in a table keyed on the hash, and the original text is lost. |
| B | `string`, any length, columns sized per store | Rejected: the narrowest store and broker field decides what can travel; an unbounded string moves the failure to the relay. |
| C | **`string`, 1 to 128 UTF-16 code units, no control characters, checked at staging and on read** | **Chosen.** 128 is the SQL Server `message_id` column (`nvarchar(128)`) and the Service Bus message ID limit. |

The same rule (`IdRules`) runs when a caller stages a message (`ArgumentException`), when an envelope is read, and, through the public `EnvelopeFormat.TryCheckId`, when a profile reads a foreign ID. The error names the limit and never contains the value, which may be hostile or secret. A longer value is not truncated: two long IDs that differ only at the end would become one message.

The default is `Guid.CreateVersion7(timeProvider.GetUtcNow())` in its canonical text form. Control characters are refused because they break broker headers and a NUL cannot be stored in PostgreSQL `text`. The limit counts UTF-16 code units, not bytes or characters a person would count, because that is what `string.Length` and the SQL Server column measure.

### 2. Stores: text columns, schema version 3, no upgrade

PostgreSQL `message_id`, `recent_message_ids` (now `text[]`) and `timeout_id` move from `uuid` to `text`. The saga `id` stays `uuid`: it names an instance and never travels. The schema version is 3. Versions 1 and 2 were never released, so there is no upgrade script: an older schema fails at startup with a message that says to drop the schema. The EF Core store already used text columns, with a binary collation on SQL Server so that `Order-1` and `order-1` are different messages, as on PostgreSQL; its schema version is unchanged.

Costs: UUIDv7 time ordering is no longer enforced by the column type, so index locality for the default IDs now depends on the B-tree behaviour of `text` with the default PostgreSQL collation rules for that column. It was not measured.

Related fixes found on the way:

- The in-memory store now refuses a second outbox row with the same ID in a tenant at commit, as the other two stores do. It silently allowed duplicates before, and one existing test (`Redelivered_event_runs_the_handler_once`) relied on that; it now simulates the duplicate delivery at the broker.
- The EF Core change tracker on SQL Server compared string keys case-insensitively, so a joined context could not stage `Order-1` and `order-1`. The model now gives the outbox tenant and message ID an ordinal comparer. The new kit case found this on SQL Server LocalDB.

### 3. The business key is a name and a value in the envelope

A business key is carried as the attributes `businesskeyname` and `businesskey`. It is set by `StageOptions.BusinessKey`, by `[BusinessKey]` on one property of the message type, or inherited from the message a handler is handling, in that order of precedence. A handler reads it from `ConsumeContext.BusinessKey`, and the receive span carries it as two tags.

`[BusinessKey]` is found once at contract registration by reflection (the type parameter carries `DynamicallyAccessedMembers`, so trimming keeps the property) and read per message through `PropertyInfo.GetValue`. This is the one place the message path reflects. The alternative, a generator, was not chosen because the message path has no generator yet for contracts registered through `ContractRegistryBuilder`; revisit if per-message cost matters. Two marked properties fail at registration. A null or empty value means no key.

The same ID rule applies to the name and the value. A claim check pointer travels as the attribute `claimcheck`: carried, never resolved, because there is no blob store.

### 4. A wire profile maps the envelope to the transport and back

`IWireProfile` has three members. `Validate` runs at staging and returns a reason or `null`. `Write` maps an envelope and payload to `WireOutput` (headers, body, native subject, native correlation ID). `TryRead` maps an `IncomingEnvelope` to a `ReceivedWire` (an `EnvelopeHeader`, which holds the `ContractKey`, and the payload to decode) or an error string.

| # | Option | Verdict |
|---|---|---|
| A | Profile in the stored envelope: the outbox keeps the wire form | Rejected: changing a route's profile would not apply to staged rows, and the relay could not resend an old row in the new form. |
| B | **Outbox keeps Sinew's own envelope; the profile is applied by the relay when sending and by the consumer when reading** | **Chosen.** One stored form, and a profile change takes effect for every unsent row. |
| C | One profile per transport instance only | Rejected: the brief needs one route in the partner format and the others in CloudEvents on the same broker. |

`WireProfiles` holds a default and optional per-destination overrides. The builder has `UseWireProfile(profile)` and `UseWireProfile(destination, profile)`. The same set is given to the stager (to validate), the relay (to write) and each subscription's consumer (to read, by the subscription's destination). A profile for a destination that no contract uses fails at startup. CloudEvents stays the default (`CloudEventsWireProfile`) and its behaviour is unchanged.

`OutgoingEnvelope` gained optional `Subject` and `CorrelationId`, and `IncomingEnvelope` gained `NativeMessageId`, `NativeCorrelationId`, `NativeSubject` and `NativeContentType`. The in-memory transport carries them. **The Azure Storage Queues transport does not**: its frame holds headers and payload only, so it ignores the native fields, and a profile that depends on one (the subject as a type source) cannot work there. This is stated in the guide.

The profile is a singleton called concurrently and keeps no per-message state.

### 5. The plain-properties profile

`Sinew.Interop.PlainPropertiesProfile` writes each envelope value as one named property and reads them back. Decisions:

- **Names are options with plain defaults** (`MessageId`, `MessageType`, `CorrelationId`, `CausationId`, `Timestamp`, `Producer`, `ContractVersion`, `ClaimCheck`). Two settings that use one name fail when the profile is created. No default name came from a real system; the brief's own contract was not available, so the defaults are neutral.
- **Native plus property writes.** Properties are always written. `WriteNativeProperties` (default on) also sets the native subject (to the contract's wire name, the operation the message performs) and native correlation ID.
- **Type resolution is ordered with an error on conflict.** `TypeSources` defaults to the type property, then the native subject. The first source with a value wins; a later source with a different value rejects the message as `InvalidEnvelope`, naming both sources. A guess here would route a message to the wrong handler.
- **The producer name comes from configuration** because the partner knows the service by a name that is not the service name in the envelope. On read it is the source, or `unknown`.
- **A feature the format cannot carry is refused at staging, not dropped.** An encrypted contract (no place for the key ID), a tenant when `TenantProperty` is null, a business key whose name collides with a configured property, and a message with both a body and a claim check pointer.
- **Unknown properties become propagated headers**, except the trace context headers, which the consumer reads from the raw headers.
- **Missing time falls back** to the broker's enqueue time, then the clock. Missing ID falls back to the native message ID; with neither, the message is rejected.
- **No reflection.** The profile is trimming and Native AOT safe by construction; it has not been published and run.

### 6. Contract names

A name this service sends must be lower case (`^[a-z0-9]+([._-][a-z0-9]+)*$`). The rule was documented before and is now enforced. A contract registered with `inboundOnly: true` may use any case, because another system owns the name, and staging it throws: sending it would put a name on the wire that this service does not own. The allowlist is unchanged: an unregistered key is rejected.

### 7. Body rules

`EmptyBodyAsObject` writes `{}` for an empty payload and reads `{}` as no payload. It is **off by default**, because turning it on changes how a real `{}` payload reads, and because `JsonContractCodec` cannot decode an empty payload, so the option is useful only with a codec that can. A claim check pointer is a plain property, and the writer refuses a body together with a pointer. No blob store is built.

### 8. An ID that arrives again with a changed payload

| # | Option | Verdict |
|---|---|---|
| A | A boolean on `MessageConsumerOptions` | Rejected: subscriptions already choose a dedupe strategy; a second knob would have to be kept consistent with it. |
| B | **A dedupe strategy, `DedupeStrategies.InboxAcceptingChangedPayload`** | **Chosen.** The default `Inbox` keeps refusing with `IdConflict`. The setting is per subscription, so per consumer. |

The store gets `InboxEntry.ReplaceOnConflict` and `InboxOutcome.Replaced`. The in-memory, PostgreSQL and EF Core stores replace the stored hash in the handler's transaction, so a failed handler leaves the old hash. A redelivery of the new payload is then a duplicate; a redelivery of the old payload is accepted as another change, so out-of-order updates flip the state, which the handler has to tolerate.

This differs in form from the wording of the brief ("a per-consumer setting"): it is a strategy value, not a flag.

## Consequences

- **Public API changes** (all pre-release): `EnvelopeHeader`, `OutgoingEnvelope`, `OutboxMessage`, `InboxEntry`, `SagaRecord`, the store SPI and the stager return and parameter types use `string`; new `BusinessKey`, `BusinessKeyAttribute`, `IWireProfile`, `WireProfiles`, `CloudEventsWireProfile`, `WireOutput`, `ReceivedWire`, `InboxOutcome.Replaced`, `DedupeStrategies.InboxAcceptingChangedPayload`, the `Sinew.Interop` package, and the `inboundOnly` parameter.
- **Envelope format version 1 changed in place.** The golden files for version 1 and version 2 were updated; no deployment holds the old form.
- **`ConsumeContext.IdempotencyKey`** is now `consumer:id`, using the ID text instead of its 32-character form. The shard hash input for default IDs changed with it. Neither has shipped.
- **Reflection per staged message** for `[BusinessKey]`, cached at registration.
- **A route's profile must be the same for the stager, relay and consumer.** The builder does this; a hand-built `MessageStager` and `OutboxRelay` must be given the same `WireProfiles`.
- **Existing tests edited:** `EnvelopeFormatTests.TryRead_when_id_is_not_a_guid_fails` became `TryRead_accepts_an_id_that_is_not_a_guid`, because IDs are opaque; `ConsumerHostTests.Redelivered_event_runs_the_handler_once` simulates the duplicate at the broker (decision 2). No test was deleted or weakened otherwise.

## Verification and what is not verified

Verified on 2026-12-06 on Windows with SDKs 10.0.x and 11.0.x: the solution builds with 0 warnings and its tests pass on `net10.0` and `net11.0`, including the store conformance kit on the in-memory store, PostgreSQL 17 in a container, and SQL Server 2022 on LocalDB (also with read-committed snapshot on). New kit cases cover string IDs (exact, case-sensitive), ID uniqueness in a tenant, and the replace-on-conflict inbox outcome.

**Not verified:**

- **Real recordings.** The acceptance fixtures in `tests/Sinew.Interop.Tests` are invented, shaped like the brief describes. A pass shows the profile does what its options say, not that a real partner's messages read or write correctly. The brief's own example contract was not in the repository, so the default property names are neutral.
- **A broker-side subscription filter.** The in-memory transport has no filters; the test evaluates the same predicate over the written properties.
- **Service Bus.** Not built. Whether its limits (message ID 128, subject, application property rules) match the assumptions here is from documentation, not a run.
- **Native AOT and trimming** of the new code, and the cost of `[BusinessKey]` reflection per message. No benchmark was run.
- **Index behaviour of `text` message IDs** against `uuid` on PostgreSQL, at volume.
- **SQL Server editions** other than LocalDB, Azure SQL, and managed PostgreSQL.
- **Contract with the design pages.** Pages under `docs/design` that describe `Guid` IDs as the design were left as designs, with a note on the envelope page.

## Revisit when

- A recording from the adopter's system exists: replace the synthetic fixtures and fix the default names and the type-source order to what the recording shows.
- The Service Bus transport is built: check the native subject, correlation and message ID mapping, and add the existing-topology mode.
- A transport other than in-memory reports native fields: Storage Queues could carry them in its frame if a profile needs them.
- `[BusinessKey]` shows up in a profile: replace the reflection with a generated reader.
- Claim check is built: the oversize rule in ADR M7 can divert instead of block. Done with [ADR M19](/adr/M19-claim-check), which uses a header of its own; the pointer property is still never resolved.
