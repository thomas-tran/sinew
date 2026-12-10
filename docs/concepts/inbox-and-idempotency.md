---
title: Inbox and idempotency
description: How the inbox records handled messages in the handler's own transaction and how idempotency receipts make a repeated request have the effect of one.
type: concept
area: durability
verified: 5457b84
---

# Inbox and idempotency

::: info Status
Built. Tested on .NET 10 and .NET 11: the consumer inbox, the settlement rules, failure policies, quarantine with replay, idempotency receipts and `.WithIdempotency()` on HTTP routes. Verified against: the in-memory transport and store and PostgreSQL 17.6, with 8 concurrent callers in memory and 6 across two processes on PostgreSQL. Not verified: a real broker, clock skew between instances. Not built: `[Idempotent]`, the `[Transactional]` unit of work, receipts on the EF Core store. Decision records: [ADR M3](/adr/M3-consumer-host), [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

Delivery is at least once, so a message can arrive twice. The inbox and idempotency receipts are how Sinew makes every effect happen once. You need them in every consumer and on every HTTP command a client may retry.

## Definition

The **inbox** is a table with one row per `(tenant, consumer, message ID)`, written in the same transaction as the handler's effects. **Idempotency** means a repeat of the same request or message has the effect of one. An **idempotency receipt** is a stored record, keyed by tenant, caller, route and client key, that lets the framework replay the first success. See the [glossary](/reference/glossary).

## Context

The [relay](/concepts/relay) sends at least once and a broker may redeliver after a lock is lost. Without a dedupe record, a duplicate runs the handler a second time and charges a card twice. The record must commit with the effects: if it were written first and the handler failed, the message would be skipped; if written after, a crash between them would run the handler twice. The inbox sits in the consumer, on a [store](/concepts/stores) transaction.

## Concepts

### Dedupe strategies

`DedupeStrategies.Inbox` (the default) inserts the inbox row inside the handler's transaction. A concurrent duplicate waits for the first transaction and then sees its result. `DedupeStrategies.HandlerIsIdempotent` keeps no record and runs the handler on every delivery; use `ConsumeContext.IdempotencyKey`, the same on every delivery of a message to a consumer, as the key of an upsert. The consumer name is part of the key, so two consumers handle the same message independently.

### Same ID, different payload

The inbox stores a hash of the payload. The same ID with another payload is rejected as `IdConflict`, never handled as a duplicate.

### Settlement

The consumer returns a decision and the transport settles, so no user code runs after settlement. Handled and duplicate messages complete. A failure retries later with a delay that doubles from `RetryBaseDelay` to `RetryMaxDelay`, up to `MaxDeliveryAttempts`, then the message is rejected as `RetriesExhausted`. A rejected message can be written to a quarantine store for an operator to list, replay or discard.

### Receipts for requests

For a request, a receipt scopes the client's `Idempotency-Key` to the route, caller and tenant, and stores a hash of the request. Only a success is stored.

## How it works

1. The consumer parses and checks the envelope. A failure rejects with a reason and the handler never runs.
2. A transaction begins and the dedupe strategy runs inside it. At this step a duplicate completes without running the handler.
3. The handler runs. Its business writes, staged messages and the inbox row are in one transaction. Atomic.
4. The transaction commits, then the message completes. If the process dies between commit and completion, the broker redelivers and the inbox row turns it into a duplicate. At least once delivery, effectively once effects.
5. If the handler or the commit throws, everything rolls back and the message is retried.

For an HTTP command the executor claims the receipt, runs the work and stores the response; a second call with the same key and the same body gets the stored response with `Idempotent-Replayed`, after the route's access steps run again. No diagram applies; the consumer path is the last three steps of the diagram on the [outbox page](/concepts/outbox).

## Using it

Wire a consumer and subscribe a destination:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#wire-consumer{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#subscribe{csharp}

Make an HTTP command idempotent:

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

## Configuration

| Option | Default | Effect |
|---|---|---|
| `MessageConsumerOptions.Dedupe`, `SubscriptionOptions.Dedupe` | `DedupeStrategies.Inbox` | Dedupe strategy |
| `MaxDeliveryAttempts` | 5 | Delivery after which a failing message is rejected |
| `RetryBaseDelay`, `RetryMaxDelay` | 1 s, 30 s | Backoff between retries |
| `QuarantineRejected` | false | Write rejected messages to the quarantine store |
| `UseMessageStore` | true | false: no transaction or inbox; the handler must be idempotent |
| `IdempotencyOptions.DefaultWindow` | 24 h | How long a receipt replays |
| `IdempotencyOptions.ConcurrentWait` | 10 s | How long a concurrent duplicate waits before a 409 |
| `RetentionOptions.Inbox` | none (off) | Age at which inbox rows are deleted; at least one hour when set |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Duplicate delivery | Completes without running the handler | Effect applied once | `sinew.duplicates` with `sinew.layer` `consumer`; outcome `duplicate` | Nothing |
| Same ID, other payload | Rejects `IdConflict` | Not handled | `sinew.quarantine.added` when quarantine is on | Find the producer that reused an ID |
| Handler throws | Rolls back, retries with backoff | Inbox row not kept | Outcome `retry` on `sinew.consumer.handled` | Fix the handler |
| Attempts exhausted | Rejects `RetriesExhausted` | Message kept by the transport or quarantine | Outcome `rejected` | List and replay from quarantine |
| Same HTTP key, different body | Returns 409 | First success stays stored | `sinew.idempotency.requests` `mismatch` | Use a new key |
| Same HTTP key from a caller who lost access since the first request | Answers with the denial, not the stored response | Stored response not leaked | The denial response | Nothing |
| Concurrent same-key request waits too long | Returns 409 with `Retry-After: 1` | One execution | `in-progress` | Retry |
| Lock lost while handling | Counts the loss; broker redelivers | Inbox removes the duplicate | `sinew.consumer.lease.lost` | Shorten the handler or renew the lease |

## Security considerations

A receipt belongs to one route, caller and tenant, so another caller cannot read it. Before the endpoint sends a stored response it runs the route's access steps again (caller, caller kind, `[Access]` policy and any resource authorizer), so a caller who lost access gets the denial. Validation is not repeated. The inbox key includes the tenant. Quarantine holds raw payloads, so restrict who can list and replay: `QuarantineService` checks no caller, and the endpoints from `MapSinewQuarantine` need an authorization policy that you name. See the [security model](/concepts/security-model).

## Limits and non-goals

The inbox grows until retention deletes rows; enable `UseRetention`. Sizing the window: the inbox window must outlast the broker's redelivery horizon. A handler's writes to a different database are not atomic with the receipt on an HTTP route. Exactly-once delivery is not provided. `[Idempotent]` does not exist; the opt-in is `.WithIdempotency(requireKey, window)`. Receipts are not on the EF Core store.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.consumer.handled` (`sinew.outcome`: `success`, `duplicate`, `retry`, `rejected`) | Messages settled |
| Counter | `sinew.duplicates` (`sinew.layer`) | Duplicates found |
| Counter | `sinew.idempotency.requests` (`outcome`: `executed`, `replayed`, `mismatch`, `in-progress`, `declined`) | Keyed requests |
| Counter | `sinew.quarantine.added`, `sinew.quarantine.resolved` | Rejected and resolved messages |
| Counter | `sinew.retention.deleted` (`sinew.kind`) | Rows deleted |

Alert on a rising `rejected` outcome and on quarantine growth. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| Consumer that changes your database | The inbox (default) |
| Consumer whose effect is a natural upsert | `HandlerIsIdempotent` with `IdempotencyKey` |
| Consumer with no database | `UseMessageStore = false` and an idempotent handler |
| Client retries of an HTTP command | `.WithIdempotency()` |

## Related

- [Consumer and inbox guide](/guide/messaging/consumer-and-inbox), [idempotency end to end](/guide/durability/idempotency), [idempotency receipts](/guide/durability/idempotency-receipts), [quarantine](/guide/durability/quarantine)
- [Consumer host design](/design/consumer-host)
- [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies)

## Next steps

Read [sagas](/concepts/sagas). To build a consumer, follow [tutorial 4](/tutorials/consume-with-the-inbox).
