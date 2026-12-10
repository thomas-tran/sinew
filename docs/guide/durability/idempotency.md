---
title: Idempotency, end to end
description: The places a duplicate can appear in a durable flow and the mechanism that handles each, with what is built and what is not.
type: concept
area: durability
verified: 7e4c371
---

# Idempotency, end to end

::: info Status
Built. Tested on .NET 10 and .NET 11: receipts (layer 1, [idempotency receipts](/guide/durability/idempotency-receipts)), producer message IDs, the consumer inbox and saga state. Verified against: the in-memory store and PostgreSQL 17.6. Not verified: a real broker. Several code blocks below are design sketches that do not compile against the current API (`[Transactional]`, `[Idempotent]`, `IMessageContext`, `[Dedupe]`, `OffsetCheckpoint`, broker-native dedupe); the built forms are `IdempotentExecutor`, `.WithIdempotency()`, `ConsumeContext.IdempotencyKey` and `DedupeStrategies`. Decision records: [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

No network system delivers a message exactly once. Sinew promises **effectively-once processing**: delivery is at least once, and every effect is applied once. This page walks through the seven places a duplicate can appear in the checkout flow, the mechanism that stops each one, and what you have to do yourself.

Broker features sold as "exactly once" (Kafka transactions, Pub/Sub exactly-once subscriptions, SQS FIFO and Service Bus duplicate detection) are used where they exist, but only to save work. Each covers only the broker's own boundary, so the framework's dedupe records stay the authority.

::: info Status
Layer 1 (API entry) and handler-level receipts are built and tested; they are described, with their limits, on [idempotency receipts](/guide/durability/idempotency-receipts). The consumer inbox (layer 4) is built ([consumer and inbox](/guide/messaging/consumer-and-inbox)). The rest of this page is the design, and the snippets below use the planned `[Idempotent]` attribute, which does not exist: in the code, a route opts in with `.WithIdempotency()` on `MapCommand`.
:::

## Quick start

The part of this page that has a compiled example is the HTTP entry (layer 1):

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

## The seven layers

| Layer | Where duplicates come from | Mechanism | Window |
|---|---|---|---|
| 1. API entry | Shopper retries, double clicks, gateway retries | `Idempotency-Key` receipt with a request hash | 24 hours by default, per route |
| 2. Producer | Relay crash after send; retried business transaction | Message ID assigned at staging, never regenerated | Until delivered |
| 3. Broker | Producer retries | Native broker dedupe where available | The broker's window; optimisation only |
| 4. Consumer | Redelivery after crash, lock loss, rebalance or replay | Dedupe record committed with the handler's effects | 7 days by default |
| 5. Downstream calls | Handler retried after it called the gateway | `IMessageContext.IdempotencyKey`, or intent-then-confirm | The provider's window |
| 6. Sagas | Duplicate or late replies | State version, processed-message set, tombstones; idempotent compensations | Saga retention (`[Saga(Retention = ...)]`, 7 days by default) |
| 7. Replay | Operator redrive | Original IDs kept; projection rebuilds bypass dedupe explicitly | — |

## Layer 1: API entry

::: warning What the code does today
Differences from the text below, all recorded in [ADR M5](/adr/M5-scheduling-and-idempotency):

- The opt-in is `.WithIdempotency(requireKey, window)` on the route, not `[Idempotent]` on the command. There is no `[Transactional]` unit of work.
- The receipt is checked when the route runs, **before** the access check inside the dispatch. A replay does not enter the dispatch, but the route's access steps (caller, caller kinds, policy and resource authorizer) run before the stored response is sent, so a caller who has lost access gets the denial. The receipt scope includes the caller (kind and subject) and the tenant, so another caller cannot read it.
- Only a success is stored. A failed request (validation, denial, 500) leaves no receipt.
- A duplicate that waits longer than `ConcurrentWait` gets 409 with `Retry-After: 1`. A different body gets 409.
- The settings are `ConfigureIdempotency` (`DefaultWindow`, `ConcurrentWait`) and the route's `window` and `requireKey`; there is no `Sinew:Idempotency:*` configuration section.
- Receipts are deleted by `PurgeExpiredAsync`, not dropped as time partitions, and nothing calls it yet.
:::

`[Idempotent]` on a command makes the unit of work store a **receipt** keyed by (tenant, caller, route, client key), together with a hash of the request body. The receipt commits in the same transaction as the order, so it exists if and only if the order does.

```bash
curl -X POST https://shop.example/orders \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: 7d0c2c9e-5b51-4c8e-9a43-1f3f0f6a2b10" \
  -H "Content-Type: application/json" \
  -d '{"cartId":"3f6e...","shipTo":{"line1":"1 George St","city":"Sydney"}}'
```

| Situation | Result |
|---|---|
| First request | Handler runs; receipt and order commit together; normal response |
| Same key, same body, after commit | Stored response returned; handler does not run |
| Same key, different body | 409 Conflict (ProblemDetails); handler does not run |
| Same key while the first request is still running | Waits up to `ConcurrentWait` for the first result, then returns it; 409 with `Retry-After` if the first has not finished |
| First request failed and rolled back | No receipt exists, so the retry runs the handler normally |
| Commit succeeded but the response was lost | The retry finds the receipt and returns the original result |

The receipt is checked before the access check, and a replay runs the access steps before it answers, as the box above says. A caller still cannot read another caller's receipt by guessing a key: the receipt is scoped by route, caller and tenant, and a request with no authenticated caller is refused before any receipt is read. Two shoppers who happen to send the same key never collide.

Set the window per route with `[Idempotent(Window = "48:00:00")]`, or for all routes with `Idempotency:DefaultWindow`. Receipts are stored in time partitions and dropped when they expire, not deleted row by row.

| Key (`Sinew:Idempotency:*`) | Default | Meaning |
|---|---|---|
| `DefaultWindow` | `24:00:00` | Receipt lifetime when the attribute sets none |
| `ConcurrentWait` | `00:00:10` | How long a concurrent duplicate waits for the first request |
| `RequireKey` | `false` | When `true`, an `[Idempotent]` route without the header returns 400 |

Without the header and with `RequireKey` off, the request runs normally and no receipt is stored. Shopper apps should generate one key per checkout attempt and reuse it on every retry of that attempt. [HTTP bindings](/guide/http) covers the header and response mapping in detail.

## Layer 2: Producer

A message ID (UUIDv7) is assigned when the message is staged in the outbox, and is stored with the row. The relay never regenerates it:

- **Relay crash after send, before mark.** The lease expires, the sweeper reclaims the row, and the broker receives the same message ID a second time. Layer 4 drops it.
- **Business transaction retried.** A transaction that rolled back left no outbox row, so a retry that stages a new ID is not a duplicate. A transaction that committed but whose caller saw a timeout is covered by layer 1: the retry returns the receipt instead of staging a second `OrderPlaced`.

**Invariant: a message ID never carries different content.** The payload is serialized once and stored as bytes. The consumer hashes those bytes and compares the hash with the one recorded for that ID. A mismatch means a producer reused an ID (a bug, or a hand-built message from a non-.NET producer), and the message is quarantined with reason `IdConflict` instead of being applied or silently dropped.

Producers outside Sinew must reuse their CloudEvents `id` on retry. When they cannot, which is common for payment-provider webhooks, dedupe on a business key instead:

> No compiled example is available for this step yet, so none is shown.

## Layer 3: Broker

Every adapter sets the broker's message identifier to the envelope's message ID, so native dedupe works when you turn it on. It is never relied on.

| Transport | Native dedupe | What it covers | What it misses |
|---|---|---|---|
| Azure Service Bus | Duplicate detection on the queue or topic (Standard and Premium); window 10 minutes by default, up to 7 days | Resends with the same `MessageId` inside the window | Anything outside the window; must be enabled when the entity is created |
| Amazon SQS FIFO | `MessageDeduplicationId` = message ID | Resends within 5 minutes | Resends after 5 minutes, for example after a long broker outage |
| Kafka | Idempotent producer (`enable.idempotence=true`, set by the adapter) | Producer retries within one producer session | A relay restart starts a new session, so a resend after a crash is a new record. Kafka transactions cover Kafka-to-Kafka only |
| Google Pub/Sub | Exactly-once subscriptions | Redelivery to a subscriber after a successful ack | Pull subscriptions only, same region only; publish-side duplicates are still possible |
| RabbitMQ | None on classic and quorum queues; streams have publisher dedupe | Stream publisher retries | Classic and quorum queues |

Enable broker dedupe on the entity, in your infrastructure templates. The `sinew` tool has no topology export. For Service Bus, also set `AzureServiceBusOptions.DuplicateDetectionWindow`: the transport's topology check then refuses a sending entity without duplicate detection, and `CreateMissing` creates entities with it. In Bicep:

```bicep
resource payments 'Microsoft.ServiceBus/namespaces/queues@2022-10-01-preview' = {
  parent: serviceBus
  name: 'payments'
  properties: {
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
    requiresSession: true
  }
}
```

Broker dedupe saves a database round trip on the consumer for the common resend. It does not change correctness, so you can leave it off.

## Layer 4: Consumer

A dedupe record commits in the same transaction as the handler's effects. The strategies are described on [consumer and inbox](/guide/messaging/consumer-and-inbox#dedupe-strategies); this section explains how they behave under duplicates.

**Inbox.** The consumer host inserts (tenant, consumer, message ID, payload hash) as part of the handler's transaction.

1. A redelivered message whose row exists is settled as a duplicate before the handler runs. The duplicates metric for layer 4 increments.
2. Two copies processed at the same time (for example, after a lock loss) both run the handler. The second insert waits on the first transaction's unique key and fails when it commits, so the second transaction rolls back with all of its effects.
3. A row with the same ID but a different payload hash quarantines the message as `IdConflict`.

**Offset checkpoint.** Per Kafka or Event Hubs partition, the store keeps a watermark (every offset below it is done) and a compact set of completed offsets above it. Key-parallel consumers finish messages out of order, which is why the set is needed. On restart or rebalance, the consumer seeks to the watermark and skips completed offsets. The checkpoint row commits with the handler's effects, so a crash can never record an offset whose effects were lost.

**Business key.** `[Dedupe(Key = ...)]` uses the inbox with the business identifier in place of the message ID.

**Handler is idempotent.** No record. The handler's write must be safe to repeat: an upsert keyed by SKU with a version check, a conditional update, a set-membership insert.

> No compiled example is available for this step yet, so none is shown.

UUIDv7 message IDs sort by creation time, which makes "only apply if newer" checks cheap.

**When dedupe cannot commit with effects.** If the handler writes somewhere the dedupe record cannot join (a Cosmos DB document outside the record's logical partition, a DynamoDB transaction over 100 items, a second database), the framework cannot make it atomic. The handler must be idempotent and say so with `[Dedupe(DedupeStrategy.HandlerIsIdempotent)]`, and startup lists the route in its report.

## Layer 5: Downstream calls

A handler that calls the payment gateway and then crashes before commit will run again, and call the gateway again. `IMessageContext.IdempotencyKey` solves this for providers that accept idempotency keys.

- It is derived from the message ID and the handler, so it is **the same on every attempt and every replay** of that message to that handler.
- Two handlers of the same message get different keys, so `ReserveStock` and the saga never collide.
- It is a URL-safe string of at most 64 characters, which fits the limits of common payment, email and SMS providers.

> No compiled example is available for this step yet, so none is shown.

Analyzer **SNW0204** warns when a handler on a durable route calls an `HttpClient` without passing `IMessageContext.IdempotencyKey`. Suppress it only for calls that are safe to repeat, such as a `GET`.

### Providers without idempotency keys: intent, then confirm

Some providers, such as a legacy card acquirer, accept no key. Record the intent in its own short transaction **before** the call, then confirm it in the unit of work **after** the call. On a retry, the existing intent tells you to ask the provider what happened instead of calling blindly.

> No compiled example is available for this step yet, so none is shown.

This needs the provider to support a lookup by your reference. If it supports neither keys nor lookups, no client-side technique makes the call safe to repeat; send such work through a [saga](/guide/sagas) step that a person reconciles.

## Layer 6: Sagas

Saga state protects itself in three ways:

- **Version.** Saga state uses optimistic concurrency. If a timeout and a reply arrive together, one commit wins and the other is retried against the new state.
- **Processed-message set.** Each saga instance records the IDs of messages it has handled, in the same transaction as its state. A duplicate `StockReserved` does not send `AuthorizePayment` twice.
- **Tombstones.** After `Complete()`, the state is kept as a tombstone for the retention window (`[Saga(Retention = ...)]`, 7 days by default), so a late message still reaches the saga. A message that finds no saga at all can be handled by `static void NotFound(TMessage m, SagaNotFoundContext ctx)`, which stages compensations in the same transaction as the dedupe record.

Late replies are business events, not duplicates, and the saga handles them explicitly:

> No compiled example is available for this step yet, so none is shown.

Messages for one saga are ordered by the correlation ID, so in normal operation one instance never processes two messages at once.

**Compensating commands must be idempotent and order-tolerant at the receiver.** The saga can send `ReleaseStock` more than once (for example, again after a late `StockReserved`), and `ReleaseStock` can reach Inventory before the `OrderPlaced` it compensates. Inventory therefore records the release for the order: a second `ReleaseStock` finds nothing left to release, and a reservation that arrives after the release is refused instead of applied. The AspireShop release handler in [part 4 of the e-commerce use case](/use-cases/ecommerce/part-4-fulfilment-recovery#build-it) is safe to repeat: it deletes the reservation and restores the stock in one statement, so a second release changes nothing. See [sagas](/guide/sagas).

## Layer 7: Replay

- **Quarantine replay** sends the original message with its original ID. If it was in fact processed (for example, it was quarantined after a successful commit whose settle failed), the dedupe record drops it. See [quarantine](/guide/durability/quarantine).
- **Projection rebuilds** must re-run messages that were already processed, so they bypass dedupe explicitly, at a rate limit, and are audited:

> Not built: no compiled example exists, so none is shown.

`BypassDedupe` is refused for consumers that are not declared `HandlerIsIdempotent`, because re-running an inbox consumer without its dedupe would repeat its effects.

## Retention and the startup check

A dedupe record is only useful while a duplicate can still arrive. **Rule: dedupe retention must be at least the longest redelivery or replay horizon of the route.**

| Transport | Horizon to compare |
|---|---|
| Kafka, Event Hubs | Topic or hub retention (a consumer can be reset to any retained offset) |
| Google Pub/Sub | Subscription message retention when seek is used |
| Service Bus, SQS, RabbitMQ | Message time-to-live, plus how long you keep dead-letter queues you may redrive |

At startup the host compares `Dedupe:RetentionDays` (default 7) with each route's horizon, where the transport reports it, and logs a warning in the usual format: what is wrong, which route, how to fix it.

```text
warn: Sinew.Startup
      Dedupe retention (7 days) is shorter than the replay horizon of consumer 'ReserveStock'
      on route 'orders.order-placed' (Kafka topic 'orders', retention 14 days).
      A message replayed after 7 days would be processed again.
      Fix: set Sinew:Dedupe:RetentionDays to 14 or more, or shorten the topic retention.
```

Set `Dedupe:RetentionCheck` to `Error` to make the host refuse to start instead (default `Warn`; `Off` disables the check). The check cannot see horizons the transport does not report, such as an operator republishing from an archive, so keep those in your runbook.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Duplicate `POST /orders` | Stored response returned without entering the dispatch, so the access check does not run again; a different payload returns 409 |
| Relay resends after a crash | Same message ID; consumer settles it as a duplicate |
| Consumer redelivery after commit | Dedupe record found; settled without running the handler |
| Same ID, different payload | Quarantined as `IdConflict` |
| Handler writes outside the dedupe transaction | Can repeat; startup report lists routes that declared `HandlerIsIdempotent` for this reason |
| Dedupe record expired before a replay | Message processed again; prevented by the retention check |
| Gateway call repeated after a crash | Same `IdempotencyKey`; the gateway returns the first result |

Duplicates are visible: a duplicates-detected metric is reported per layer (API, broker where the adapter can tell, consumer, saga). See the [metrics reference](/reference/metrics).

## Testing

Deliver the same message twice with the same ID and assert the effect happened once.

> No compiled example is available for this step yet, so none is shown.

The conformance kit runs the same scenarios against every store and transport adapter, including concurrent duplicate API commands and relay kills between send and mark.

## Limits and security considerations

- **Stored results are not encrypted.** `IdempotentExecutor` stores the bytes your work function returns, as returned. It does not use the message key provider, and it does this even when the message that caused the work was encrypted. Anyone who can read the receipt table can read the results. Encrypt inside the work function, or return no personal data (return an ID and look the data up). An opt-in result protector may be added after 1.0; it does not exist now.
- **Keys can appear in exception messages.** Exceptions from the executor include the correlation and receipt keys. If a key is a business identifier, check what your logging does with exception text.
- **A receipt expires with its window.** After the window (24 hours by default), the same key runs the work again.

## Related

- [Durable messaging](/guide/durability/)
- [HTTP bindings and idempotency keys](/guide/http)
- [Sagas](/guide/sagas)
- [Quarantine](/guide/durability/quarantine)
- [Consumer host design](/design/consumer-host)
- [Analyzers reference](/reference/analyzers)
