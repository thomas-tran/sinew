---
title: Quarantine
description: How a consumer parks messages it rejects in the message store, and how an operator lists, replays or discards them with QuarantineService.
type: concept
area: durability
verified: af13b92
---

# Quarantine

::: info Status
Built and tested on net10.0 and net11.0. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, the EF Core store on PostgreSQL and SQL Server (LocalDB), through the quarantine conformance kit. Not verified: any real broker, deletion at large table sizes. Not built: admin HTTP endpoints, a CLI, fingerprints and grouping, replay rate limits, authorization and an audit trail inside the service, quarantine for outbox rows. Decision records: [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies), [ADR M14](/adr/M14-retention-and-receiver-supervision).
:::

Quarantine keeps a message that a consumer rejected, in the service's own message store, so an operator can fix the cause and replay it or give it up. It is off by default and is switched on per subscription.

## Definition

**Quarantine** is a record in the message store, written by a consumer when it rejects a message, holding the stored envelope, the payload bytes and a reason code. A **replay** runs the stored message through the same consumer again. See the [glossary](/reference/glossary).

## Context

A consumer rejects a message that cannot be handled and will not succeed on retry: an unreadable envelope, an unknown contract, a changed payload under a known ID, or retries used up. Without quarantine the transport settles the message as rejected and the broker deletes or dead-letters it. With `QuarantineRejected` the consumer writes the record first, then settles. Messages that are retried are not quarantined.

## Concepts

### Reason codes

The reason is a `RejectReason` constant, or a handler-specific code from a failure policy.

| Reason | Meaning |
|---|---|
| `InvalidEnvelope`, `UnsupportedContentType`, `Oversize`, `DecodeFailed` | The message could not be read |
| `UnknownContract`, `NoHandler` | This consumer has no contract or handler for it |
| `Expired` | The message was past its expiry |
| `IdConflict` | The same message ID arrived with a different payload |
| `RetriesExhausted` | The delivery count reached the limit |
| `EncryptionRequired`, `UnknownKey`, `DecryptFailed` | Encryption refusals; see [encryption](/guide/security/encryption) |

### Status

A record is `Active`, `Replayed` or `Discarded`. Resolving a record stores who did it (`ResolvedBy`), when, and an optional note.

## How it works

1. The consumer rejects a message and, because `QuarantineRejected` is true, opens a store transaction.
2. It writes a `QuarantineEntry` (ID `q-` plus a GUID, tenant, consumer name, message ID, reason, description, delivery count, stored envelope and payload) and commits. A redelivery of a message that is already quarantined adds nothing.
3. The transport settles the message as rejected. If the store write fails, the message is not settled and the broker redelivers it. Nothing is lost.
4. An operator calls `QuarantineService.ListAsync`, then `ReplayAsync` or `DiscardAsync`.
5. `ReplayAsync` reads the record, reads the stored envelope back and runs it through the consumer that rejected it, with that consumer's wire profile, allowlist, dedupe and handler. The delivery count restarts at 1. Only a handled message resolves the record as `Replayed`. A replay that fails again returns `StillFailing` and the record stays active.

Replay is at least once. The record is resolved after the handler's transaction commits, so a crash between the two leaves the record active. A second replay then finds the inbox record and does not run the handler again (this holds for the inbox dedupe strategy; `HandlerIsIdempotent` runs the handler again).

| `ReplayOutcome` | Meaning |
|---|---|
| `Handled` | The consumer handled it; the record is `Replayed` |
| `StillFailing` | The consumer still refuses or fails it; the record stays active |
| `NotFound` | No record has that ID |
| `NotActive` | Already replayed or discarded |
| `UnknownConsumer` | This service has no subscription with the record's consumer name |
| `Unreadable` | The stored envelope was written by a newer version or is damaged |

## Using it

Turn quarantine on for a subscription:

<<< @/../samples/DocSamples/Lifecycle.cs#quarantine-subscription{csharp}

Then resolve what it parked, from your own protected endpoint or tool:

<<< @/../samples/DocSamples/Lifecycle.cs#operate-quarantine{csharp}

`QuarantineService` is registered by `AddSinewMessaging`. `ListAsync` returns the oldest active records first, 100 at most unless `QuarantineQuery.MaxRecords` says otherwise.

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `SubscriptionOptions.QuarantineRejected` | `false` | `true` or `false` | Park every rejected message before settling. Needs a store with `IQuarantineTransaction` and `UseMessageStore` true; startup fails otherwise |
| `QuarantineQuery.Consumer`, `Reason`, `Tenant` | `null` | Text | Filters. A `Tenant` of `null` lists every tenant; the empty string selects entries with no tenant |
| `QuarantineQuery.Status` | `Active` | `Active`, `Replayed`, `Discarded`, or `null` for all | Which records to list |
| `QuarantineQuery.MaxRecords` | 100 | Positive integer | Page size |
| `RetentionOptions.ResolvedQuarantine` | `null` (off) | A positive age | Deletes replayed and discarded records older than this. Active records are never deleted. See [retention](/guide/messaging/retention) |

## Behaviour under failure

| Failure | What the framework does | What you see | What you do |
|---|---|---|---|
| Store unavailable while quarantining | The message is not settled; the broker redelivers | Redelivery with the same message ID | Restore the store |
| Store has no quarantine support | The consumer throws `InvalidOperationException` | A message that names `IQuarantineTransaction` | Use the in-memory, PostgreSQL or EF Core store |
| Replay fails again | The record stays active | `StillFailing`, log event 211 | Fix the cause, replay again |
| Crash after the handler committed | The record stays active | The next replay finds the inbox record | Replay again |
| Stored envelope unreadable | The record stays active | `Unreadable`, log event 213 | Discard it, or replay with a newer version |

## Security considerations

`QuarantineService` is an operator API with no authorization. It checks no caller and applies no tenant scope. `ListAsync`, `GetAsync`, `ReplayAsync` and `DiscardAsync` act on any ID, and `QuarantineQuery.Tenant` is a filter, not an access check. The `actor` string is recorded as given and written to the log (events 210 and 212); Sinew does not authenticate it. Protect the endpoint that calls the service and pass the identity you verified, as the [Aspire shop sample](/guide/samples/aspire-shop-design#quarantine-and-replay) does. For per-tenant administrators, read the record with `GetAsync`, compare its `Tenant` with the caller's, then replay.

Payloads are returned as stored: an encrypted payload stays encrypted. The quarantine table holds message data, so protect the database as you protect business data.

## Limits and non-goals

- Not built: admin endpoints, the CLI, fingerprints and grouping, replay rate limits and stop-after-failure, a parked-key state, native dead-letter mirroring, an audit trail separate from the record.
- Outbox rows have no quarantine: an unreadable outbox row blocks its shard. See the [outbox runbook](/guide/operations/outbox-runbook).
- Resolved records stay until [retention](/guide/messaging/retention) deletes them.

## Operations

| Metric | Unit | Tag | Meaning |
|---|---|---|---|
| `sinew.quarantine.added` | `{message}` | `sinew.reason` | Rejected messages written to quarantine |
| `sinew.quarantine.resolved` | `{message}` | `sinew.resolution` (`replayed`, `discarded`) | Records an operator resolved |

Alert on a rising rate of `sinew.quarantine.added` per reason. A count of active records that keeps growing is an incident, not a retention problem.

## Compare and choose

Use quarantine for messages that need a person. Use [failure policies](/guide/messaging/consumer-lifecycle) for retry and delay. Without quarantine, a rejected message is settled as rejected and the broker decides what happens to it.

## Related

- [Consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [Error handling](/guide/handlers/error-handling)
- [Retention](/guide/messaging/retention)
- [Message store schema](/design/message-store-schema)
- [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies)
