---
title: Quarantine
description: How a consumer parks messages it rejects, and the relay damaged outbox rows, in the message store, and how an operator lists, replays or discards them.
type: concept
area: durability
verified: d6af5f1
---

# Quarantine

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, the EF Core store on PostgreSQL and SQL Server (LocalDB), through the quarantine and outbox quarantine conformance kits. Not verified: any real broker, deletion at large table sizes. Not built: fingerprints of exceptions, bulk discard, an audit trail separate from the record. The operator endpoints (`MapSinewQuarantine`) and the `sinew quarantine` commands are built. The built tool is tested against the real endpoints in memory and against the Aspire shop's inventory service on PostgreSQL and Azurite; neither has run against a deployed service behind a real identity provider. A Native AOT publish of a sample that maps the endpoints runs without warnings on Windows and in CI on Linux. Decision records: [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies), [ADR M14](/adr/M14-retention-and-receiver-supervision), [ADR M18](/adr/M18-outbox-quarantine) (outbox rows, not yet reviewed by the owner).
:::

Quarantine keeps a message that a consumer rejected, in the service's own message store, so an operator can fix the cause and replay it or give it up. It is off by default and is switched on per subscription. The relay can keep damaged [outbox rows](#outbox-rows) there too, which is a separate option.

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
| `UnreadableOutboxRow` | The relay found a damaged outbox row and parked it. The message was never sent. See [outbox rows](#outbox-rows) |

### Status

A record is `Active`, `Replayed` or `Discarded`. Resolving a record stores who did it (`ResolvedBy`), when, and an optional note.

## How it works

1. The consumer rejects a message and, because `QuarantineRejected` is true, opens a store transaction.
2. It writes a `QuarantineEntry` (ID `q-` plus a GUID, tenant, consumer name, message ID, reason, description, delivery count, stored envelope and payload) and commits. A redelivery of a message that is already quarantined adds nothing. A message refused as `Oversize` is stored without its payload: the receive limit exists so a sender cannot make the service hold large payloads. Its size is in the description, and it cannot be replayed; discard it.
3. The transport settles the message as rejected. If the store write fails, the message is not settled and the broker redelivers it. Nothing is lost.
4. An operator lists, then replays or discards, from [the command line](#command-line-and-endpoints) or from code with `QuarantineService.ListAsync`, `ReplayAsync` and `DiscardAsync`.
5. `ReplayAsync` reads the record, reads the stored envelope back and runs it through the consumer that rejected it, with that consumer's wire profile, allowlist, dedupe and handler. The delivery count restarts at 1. Only a handled message resolves the record as `Replayed`. A replay that fails again returns `StillFailing` and the record stays active.

A replay resolves the record in the same transaction as the handler's work, so the record says `Replayed` exactly when that work committed, and a crash part way leaves it active with nothing committed. A discard or a second replay that resolves the record first makes this replay return `NotActive` without running the handler. One that comes while the replay runs does not succeed: on PostgreSQL and SQL Server it waits for the replay's transaction and then finds the record resolved. A message that an earlier delivery already handled (the inbox has it) is acknowledged without running the handler again; with `HandlerIsIdempotent` the handler runs again. A consumer without a message store has no transaction to resolve the record in, so for it the record is resolved after the handler ran, and a resolve that loses to a discard is logged.

| `ReplayOutcome` | Meaning | Record afterwards |
|---|---|---|
| `Handled` | The consumer handled it, or its inbox shows that an earlier delivery did | `Replayed` |
| `StillFailing` | The consumer still refuses or fails it | Active |
| `NotFound` | No record has that ID | None |
| `NotActive` | Already replayed or discarded, or resolved first by a discard or replay that raced this one | Unchanged |
| `UnknownConsumer` | This service has no subscription with the record's consumer name | Active |
| `Unreadable` | The stored envelope was written by a newer version or is damaged | Active |
| `Released` | Outbox rows only: the row is in the outbox again and the relay sends it | `Replayed` |
| `AlreadyInOutbox` | Outbox rows only: the outbox already holds a message with this ID | Active |

### Outbox rows

A relay that finds an outbox row whose stored envelope is damaged blocks the row's shard, because sending the rows behind it could break the order of a key. With `RelayOptions.UnreadableRows` set to `Quarantine` it parks the row instead and goes on with the shard:

<<< @/../samples/DocSamples/Lifecycle.cs#quarantine-outbox-rows{csharp}

**This breaks per-key order for the ordering key of the parked row.** Later messages of that key are sent without it, and if you release it, it is sent after them. That is why the option is off by default. Leave it off when a consumer must never see message 3 of a key without message 2.

- The relay deletes the row from the outbox and writes the record in one transaction. The record holds the whole row: payload, damaged envelope, destination, topic, ordering key, shard and due time. Its consumer name is `sinew.outbox-relay`.
- Only damage that no build can read is parked. A row that a newer build wrote, a wire profile that cannot write the message, a broker failure and a store failure never park a row.
- `ReplayAsync` puts the row back in the outbox under its original message ID and does not run a handler. It answers `Unreadable` while the envelope is still damaged, so a release needs a repair first. The [outbox runbook](/guide/operations/outbox-runbook#a-parked-row) has the statements.
- `DiscardAsync` gives the message up.
- The store must implement `IOutboxQuarantineStore`, as the in-memory, PostgreSQL and EF Core stores do. Otherwise the host does not start.
- Turn it on after every instance of the service runs a version that has the option. A 1.0.0 instance shows the records in a listing, but answers `UnknownConsumer` to a replay and leaves the record active.

## Using it

Turn quarantine on for a subscription:

<<< @/../samples/DocSamples/Lifecycle.cs#quarantine-subscription{csharp}

Then resolve what it parked, from your own protected endpoint or tool:

<<< @/../samples/DocSamples/Lifecycle.cs#operate-quarantine{csharp}

`QuarantineService` is registered by `AddSinewMessaging`. `ListAsync` returns the oldest active records first, 100 at most unless `QuarantineQuery.MaxRecords` says otherwise.

### Command line and endpoints

`MapSinewQuarantine` maps four endpoints that call `QuarantineService`, and `sinew quarantine` is the client for them. The tool does not open your database and does not run your code: the service replays the message through its own handlers.

<<< @/../samples/DocSamples/QuarantineAdmin.cs#map-quarantine{csharp}

The endpoints are for operators of the whole service. One policy covers every consumer and every tenant; the `tenant` filter of a listing narrows what is shown and grants nothing. Give the policy only to people who may read and replay any tenant's messages.

The policy name is required: a blank name throws `ArgumentException`, and mapping without `AddSinewMessaging` or without authorization registered throws `InvalidOperationException` at startup. Each endpoint checks the policy itself as well as through the authorization middleware, because ASP.NET Core skips every policy of an endpoint that also carries `AllowAnonymous` metadata, for example from an enclosing route group. Even so, review the route groups you map them into. Serve them over HTTPS: the CLI sends a bearer token.

| Endpoint | Does | Answers |
|---|---|---|
| `GET /sinew/quarantine` | Lists records, oldest first, without the payload or the envelope | 200 with an array; 400 with a validation problem for a bad filter |
| `GET /sinew/quarantine/{id}` | Reads one record, without the payload or the envelope | 200; 404 with a problem body |
| `POST /sinew/quarantine/{id}/replay` | Replays through the consumer that rejected it, or puts a parked outbox row back in the outbox | A body `{"outcome":"..."}` with 200 for `Handled`, `StillFailing` or `Released`, 404 for `NotFound`, 409 for `NotActive`, `UnknownConsumer`, `Unreadable` or `AlreadyInOutbox` |
| `POST /sinew/quarantine/{id}/discard` | Gives the message up. Optional body `{"note":"..."}` of at most 1000 characters | 204; 400 with a validation problem for a body that is not JSON, is over 8 KiB, or has a longer note; 404 with a problem body if the record does not exist or is not active |

List filters are `consumer`, `reason`, `tenant`, `status` (`active`, the default, `replayed`, `discarded` or `all`) and `max` (100 by default, 1000 at most). Every endpoint answers 401 to a caller that is not authenticated and 403 when the policy denies the caller. Replay and discard also need a `sub` claim (or a name identifier) on the caller and answer 403 with a problem body without one, because the record stores who resolved it. Listing and reading do not.

Replay and discard answer 403 to a request that a browser sends from another site (`Sec-Fetch-Site` other than `same-origin` or `none`), unless it carries an `Authorization` header. This protects an operator who signs in with a cookie. The tool is not affected. All answers have `Cache-Control: no-store`.

```bash
export SINEW_TOKEN=$(az account get-access-token --resource api://inventory-admin --query accessToken -o tsv)

sinew quarantine list --url https://inventory.example.com/sinew/quarantine --consumer inventory --reason unknown-sku
sinew quarantine show q-0193a1f2 --url https://inventory.example.com/sinew/quarantine
sinew quarantine replay q-0193a1f2 --url https://inventory.example.com/sinew/quarantine
sinew quarantine list --group --url https://inventory.example.com/sinew/quarantine
sinew quarantine replay --all --consumer inventory --reason unknown-sku --rate 5 --url https://inventory.example.com/sinew/quarantine
sinew quarantine discard q-0193a1f2 --note "Test order from the load rehearsal" --url https://inventory.example.com/sinew/quarantine
```

The tool reads the bearer token from `SINEW_TOKEN`, or from the variable named by `--token-env`. There is no option that takes the token on the command line, so it cannot reach shell history or a process listing. It refuses to send a token over plain `http` to any host but localhost, and it does not follow redirects. `--json` prints the response body unchanged for scripts.

#### Many messages at once

After an outage or a bad deployment, first see what there is. `list --group` counts the records that have the same consumer, reason and description, largest group first, with the ID of the oldest one. The description comes from the refusal, so messages with one cause usually share it. A description that contains a value, such as an order number, puts each message in a group of its own.

Then replay. `replay --all` lists the active records that match `--consumer`, `--reason` and `--tenant`, and replays them one at a time, oldest first:

| Option | Default | Effect |
|---|---|---|
| `--rate` | 10 | The most replays per second, from 0.01 to 1000. A slow handler makes it slower, because the next replay waits for the last one |
| `--stop-after` | 1 | How many failures end the run. A failure is any outcome that leaves the record active. A record that someone else resolved first is not one |
| `--max` | 100 | How many records to read, 1000 at most. The tool says when more may be waiting |

The default stops at the first failure, so a cause that is not fixed costs one failed replay instead of a hundred. The failed record stays the oldest, and the next run starts with it: fix or discard it first, or raise `--stop-after`.

Replaying oldest first keeps the order in which messages were parked. Messages that were handled in the meantime ran before them, and with `--stop-after` above 1 a later message of the same key runs although an earlier one failed. A handler that needs strict order per key has to check it.

The service has no bulk call: the tool sends one request per message, so every replay has its own transaction and its own entry against the caller. From code, loop over `ListAsync` and `ReplayAsync` in the same way.

| Exit code | Meaning |
|---|---|
| 0 | Done: listed, shown, replayed and handled, released to the outbox, or discarded. For `replay --all`: no replay failed |
| 1 | The operation ran and did not succeed: `StillFailing`, `NotFound`, `NotActive`, `UnknownConsumer`, `Unreadable`, `AlreadyInOutbox`, or a record that does not exist. For `replay --all`: at least one replay failed |
| 2 | The tool could not do it: bad arguments, no route to the service, 401, 403, 400, a server error, or a URL that is not the quarantine endpoint |

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `SubscriptionOptions.QuarantineRejected` | `false` | `true` or `false` | Park every rejected message before settling. Needs a store with `IQuarantineTransaction` and `UseMessageStore` true; startup fails otherwise |
| `RelayOptions.UnreadableRows` | `Block` | `Block` or `Quarantine` | What the relay does with a damaged outbox row. `Quarantine` needs a store with `IOutboxQuarantineStore`; startup fails otherwise |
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
| Crash during a replay | The handler's work and the record's resolution commit together or not at all | Before the commit, the record stays active with nothing committed; after it, the record is `Replayed` and another replay returns `NotActive` | Replay again if the record is still active |
| Stored envelope unreadable | The record stays active | `Unreadable`, log event 213 | Discard it, or replay with a newer version. An outbox row can be [repaired](/guide/operations/outbox-runbook#a-parked-row) |
| Store unavailable while the relay parks an outbox row | The row stays in the outbox, its shard is blocked and backs off, other shards continue | Log event 107 | Restore the store |
| Relay crash while it parks an outbox row | The row is in the outbox or in the quarantine, never in both and never lost | At most the usual lease takeover | Nothing |

## Security considerations

`QuarantineService` is an operator API with no authorization. It checks no caller and applies no tenant scope. The mapped endpoints add the authorization policy you name, and record the caller's `sub` claim as the actor. They apply no tenant scope either, so an operator who passes the policy can read and resolve any tenant's records. `ListAsync`, `GetAsync`, `ReplayAsync` and `DiscardAsync` act on any ID, and `QuarantineQuery.Tenant` is a filter, not an access check. The `actor` string is recorded as given and written to the log, for an action that succeeded (events 210, 212 and 215), a replay that failed (211, 213 and 214) and an action that was refused (216 and 217); Sinew does not authenticate it. Protect the endpoint that calls the service and pass the identity you verified, as the [Aspire shop sample](/guide/samples/aspire-shop-design#quarantine-and-replay) does. For per-tenant administrators, read the record with `GetAsync`, compare its `Tenant` with the caller's, then replay.

Payloads are returned as stored, so an encrypted payload stays encrypted. A listing for display can leave them out with `QuarantineQuery.IncludeEnvelopeAndPayload = false`, which the endpoints do. The quarantine table holds message data, so protect the database as you protect business data.

## Limits and non-goals

- Not built: a fingerprint of the exception (`list --group` uses the reason and the description), a `--since` filter, a parked-key state, native dead-letter mirroring, an audit trail separate from the record, per-tenant operator scoping, discard of many records, an endpoint that replays many records in one call.
- The rate limit is the tool's. Two operators who run `replay --all` at the same time each have their own. A record is still replayed once.
- Outbox rows are parked only when `RelayOptions.UnreadableRows` is `Quarantine`. By default a damaged row blocks its shard. See the [outbox runbook](/guide/operations/outbox-runbook).
- Resolved records stay until [retention](/guide/messaging/retention) deletes them.

## Operations

| Metric | Unit | Tag | Meaning |
|---|---|---|---|
| `sinew.quarantine.added` | `{message}` | `sinew.reason` | Rejected messages and parked outbox rows written to quarantine |
| `sinew.quarantine.resolved` | `{message}` | `sinew.resolution` (`replayed`, `released`, `discarded`) | Records an operator resolved |
| `sinew.relay.rows.quarantined` | `{row}` | `sinew.shard` | Damaged outbox rows the relay parked |

Alert on a rising rate of `sinew.quarantine.added` per reason. Two warnings mean that a message was not kept. Event 326, at the start, names a consumer whose transport has no dead-letter queue and that does not quarantine. Event 205 names a rejected message whose ID is already in the quarantine. A count of active records that keeps growing is an incident, not a retention problem.

## Compare and choose

Use quarantine for messages that need a person. Use [failure policies](/guide/messaging/consumer-lifecycle) for retry and delay. Without quarantine, a rejected message is settled as rejected and the broker decides what happens to it.

## Related

- [Diagnostics and the sinew CLI](/guide/diagnostics#quarantine)
- [Consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [Error handling](/guide/handlers/error-handling)
- [Retention](/guide/messaging/retention)
- [Message store schema](/design/message-store-schema)
- [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies)
- [ADR M16](/adr/M16-quarantine-operator-endpoints-and-cli)
- [ADR M18](/adr/M18-outbox-quarantine)
