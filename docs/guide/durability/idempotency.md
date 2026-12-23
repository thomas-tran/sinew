---
title: Idempotency, end to end
description: The places a duplicate can appear in a durable flow and the mechanism that handles each, with what is built and what is not.
type: concept
area: durability
verified: 5457b84
---

# Idempotency, end to end

::: info Status
Built. Tested on .NET 10 and .NET 11: HTTP and handler receipts (layer 1, [idempotency receipts](/guide/durability/idempotency-receipts)), producer message IDs, the consumer inbox and saga state. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, and Azurite and a fake namespace for the transports. Not verified: a real broker. Not built: `[Idempotent]`, `[Dedupe]`, `IMessageContext`, a startup check of the dedupe window against the transport's redelivery horizon, offset checkpoints, bypassing dedupe for a projection rebuild, and every broker other than Azure Service Bus, Azure Storage Queues and RabbitMQ. Decision records: [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

No network system delivers a message exactly once. Sinew promises **effectively-once processing**: delivery is at least once, and every effect that goes through a store transaction is applied once. This page walks through the places a duplicate can appear in the checkout flow, the mechanism that stops each one, and what you have to do yourself.

Broker features sold as "exactly once" cover only the broker's own boundary. Sinew uses a broker's duplicate detection where the transport offers it, but only to save work. The framework's dedupe records stay the authority.

## Quick start

The HTTP entry (layer 1) has a compiled example:

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

## The layers

| Layer | Where duplicates come from | Mechanism | Window |
|---|---|---|---|
| 1. API entry | Shopper retries, double clicks, gateway retries | `Idempotency-Key` receipt with a request hash | 24 hours by default, per route |
| 2. Producer | Relay crash after send; retried business transaction | Message ID assigned at staging, never regenerated | Until delivered |
| 3. Broker | Producer retries | Native duplicate detection, Azure Service Bus only; an optimisation | The entity's window |
| 4. Consumer | Redelivery after crash, lock loss or replay | Inbox record committed with the handler's effects | Until retention deletes the record; for ever by default |
| 5. Downstream calls | Handler retried after it called the gateway | `ConsumeContext.IdempotencyKey`, or intent then confirm | The provider's window |
| 6. Sagas | Duplicate or late replies | State version, recent message IDs, tombstones; idempotent compensations | `SagaDefinition.Retention`, 7 days by default |
| 7. Replay | Operator replay from quarantine | Original IDs kept | The inbox window |

## Layer 1: API entry

A route opts in with `.WithIdempotency(requireKey, window)` on `MapCommand`. The route stores a **receipt** keyed by tenant, caller, route and client key, with a hash of the request. The receipt commits with the Sinew work of the request, so it exists if and only if that work committed. The details are on [idempotency receipts](/guide/durability/idempotency-receipts); in short:

```bash
curl -X POST https://shop.example/orders \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: 7d0c2c9e-5b51-4c8e-9a43-1f3f0f6a2b10" \
  -H "Content-Type: application/json" \
  -d '{"cartId":"3f6e...","shipTo":{"line1":"1 George St","city":"Sydney"}}'
```

| Situation | Result |
|---|---|
| First request | The handler runs and the response is stored |
| Same key, same body, after the first committed | The stored response with `Idempotent-Replayed: true`; the handler does not run |
| Same key, different body | 409 Conflict |
| Same key while the first request is still running | Waits up to `ConcurrentWait`, then replays; 409 with `Retry-After: 1` if the first has not finished |
| First request failed | Nothing stored; the retry runs the handler |
| Commit succeeded but the response was lost | The retry finds the receipt and returns the original response |

A replay does not enter the dispatch, but the route's access steps (caller, caller kinds, policy and resource authorizer) run before the stored response is sent, so a caller who has lost access gets the denial. The receipt is scoped by route, caller and tenant, and an anonymous request is refused before any receipt is read, so two shoppers who send the same key never collide.

Without the header and with `requireKey` off, the request runs normally and no receipt is stored. A shopper app should generate one key per checkout attempt and reuse it on every retry of that attempt. [HTTP bindings](/guide/http) covers the header and the response mapping.

## Layer 2: Producer

A message ID (a version 7 UUID in text form unless the caller sets one through `StageOptions.MessageId`) is assigned when the message is staged in the outbox and stored with the row. The relay never regenerates it:

- **Relay crash after send, before mark.** The claim lapses, a relay claims the row again, and the broker receives the same message ID a second time. Layer 4 drops it.
- **Business transaction retried.** A transaction that rolled back left no outbox row, so a retry that stages a new ID is not a duplicate. A transaction that committed but whose caller saw a timeout is covered by layer 1: the retry returns the receipt instead of staging a second `OrderPlaced`.

**Invariant: a message ID never carries different content.** The payload is serialized once and stored as bytes. The consumer hashes those bytes and compares the hash with the one recorded for that ID. A mismatch means a producer reused an ID, and the consumer rejects the message as `IdConflict`. With `QuarantineRejected` it is parked in [quarantine](/guide/durability/quarantine).

Producers outside Sinew should reuse their CloudEvents `id` on retry. If a producer cannot, for example a payment-provider webhook that sends a new ID each time, the inbox cannot recognise the repeat. Sinew has no dedupe on a business key. Make the handler idempotent with a key of your own and set `DedupeStrategies.HandlerIsIdempotent`, or `DedupeStrategies.InboxAcceptingChangedPayload` for a producer that legitimately sends an updated message under the same ID.

## Layer 3: Broker

Azure Service Bus is the only transport with native duplicate detection. The transport sends the envelope ID as the Service Bus message ID, so an entity with duplicate detection drops a second send with the same ID inside its window.

| Transport | Native duplicate detection | What it covers |
|---|---|---|
| Azure Service Bus | Yes, when `AzureServiceBusOptions.DuplicateDetectionWindow` is set (20 seconds to 7 days) | Resends with the same ID inside the window |
| Azure Storage Queues | No | Nothing |
| In-memory | No | Nothing |

Enable duplicate detection on the entity in your infrastructure templates; the `sinew` tool creates no entities and generates no templates. When you set `DuplicateDetectionWindow`, the transport's topology check refuses a sending entity that has no duplicate detection or a shorter window, and `CreateMissing` creates entities with it. In Bicep:

```bicep
resource payments 'Microsoft.ServiceBus/namespaces/queues@2022-10-01-preview' = {
  parent: serviceBus
  name: 'payments'
  properties: {
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
  }
}
```

Broker dedupe saves a database round trip on the consumer for the common resend. It does not change correctness, so you can leave it off.

## Layer 4: Consumer

A dedupe record commits in the same transaction as the handler's effects. The strategies are described on [consumer and inbox](/guide/messaging/consumer-and-inbox#dedupe-strategies); this section explains how they behave under duplicates.

**Inbox (the default).** The consumer records (tenant, consumer, message ID, payload hash) inside the handler's transaction.

1. A redelivered message whose record exists is completed as a duplicate before the handler runs, and `sinew.duplicates` with `sinew.layer=consumer` counts it.
2. Two copies at the same time, for example after a lock loss: the second waits for the first transaction. If the first commits, the second completes as a duplicate. If the first fails, the second runs the handler itself. The handler's effects commit once.
3. A record with the same ID and a different payload hash rejects the message as `IdConflict`.

**Handler is idempotent.** `DedupeStrategies.HandlerIsIdempotent` keeps no record, so every delivery runs the handler. The handler's write must be safe to repeat: an upsert keyed by SKU with a version check, a conditional update, a set-membership insert. A consumer with no message store (`UseMessageStore = false`) has no inbox, so every delivery runs its handler.

**When dedupe cannot commit with effects.** If the handler writes somewhere the inbox record cannot join, such as a second database, Sinew cannot make the write atomic. The handler must be idempotent on its own.

## Layer 5: Downstream calls

A handler that calls the payment gateway and then crashes before commit runs again, and calls the gateway again. `ConsumeContext.IdempotencyKey` helps with providers that accept an idempotency key:

- It is the consumer name and the message ID, so it is **the same on every delivery and every replay** of that message to that consumer.
- Two consumers of the same message get different keys, so `ReserveStock` and the saga never collide.
- It is plain text of the form `{consumer}:{message ID}`. Check it against the key length and character rules of your provider.

### Providers without idempotency keys: intent, then confirm

Some providers, such as a legacy card acquirer, accept no key. Record the intent in its own short transaction **before** the call, then confirm it in the handler's transaction **after** the call. On a retry, the existing intent tells you to ask the provider what happened instead of calling blindly. This needs the provider to support a lookup by your reference. If it supports neither keys nor lookups, no client-side technique makes the call safe to repeat; send such work through a [saga](/guide/sagas) step that a person reconciles.

## Layer 6: Sagas

Saga state protects itself in three ways:

- **Version.** Saga state uses optimistic concurrency. If a timeout and a reply arrive together, one commit wins and the other handler runs again against the new state (`SagaOptions.ConflictRetries`, 3 by default, then the broker retries).
- **Recent message IDs.** Each instance records the IDs of its most recent messages (`SagaOptions.RecentMessageIds`, 32 by default) in the same transaction as its state. A duplicate `StockReserved` does not send `AuthorizePayment` twice.
- **Tombstones.** After `Complete()`, the state is kept as a tombstone for `SagaDefinition.Retention` (7 days by default), so a late message still reaches the saga. A message that finds no instance is retried for `SagaOptions.NotFoundRetryWindow` (2 minutes by default), then `SagaDefinition.NotFound<TMessage>` runs. Its `SagaNotFoundContext` stages compensations in the same transaction as the dedupe record.

Late replies are business events, not duplicates, and the saga handles them explicitly by checking its stage.

**Compensating commands must be idempotent and order-tolerant at the receiver.** The saga can send `ReleaseStock` more than once (for example, again after a late `StockReserved`), and `ReleaseStock` can reach Inventory before the `OrderPlaced` it compensates. The AspireShop release handler in [part 4 of the e-commerce use case](/use-cases/ecommerce/part-4-fulfilment-recovery#build-it) is safe to repeat: it deletes the reservation and restores the stock in one statement, so a second release changes nothing. See [sagas](/guide/sagas).

## Layer 7: Replay

**Quarantine replay** runs the stored message again with its original ID, through the same consumer and its dedupe strategy. If the message was in fact handled before (the inbox has it), the replay is acknowledged without running the handler. See [quarantine](/guide/durability/quarantine).

A projection rebuild that must re-run messages already handled is not built: there is no way to bypass the inbox. Use a consumer with `HandlerIsIdempotent` for that work.

## Retention of dedupe records

A dedupe record is only useful while a duplicate can still arrive. **Rule: the inbox window must be at least the longest redelivery or replay horizon of the route.**

| Transport | Horizon to compare |
|---|---|
| Azure Service Bus | Message time to live, plus how long you keep dead-letter messages you may redrive, plus the longest relay outage you accept |
| Azure Storage Queues | The transport sends messages that never expire in the queue, so only the longest relay outage you accept and how long you keep quarantined messages you may replay |

By default nothing deletes inbox records, which is the only setting under which a duplicate is never handled twice. If you call `UseRetention` and set `RetentionOptions.Inbox`, the window must be at least one hour; the host refuses a shorter one at start. Sinew does not compare the window with the transport's horizon, so check it yourself. See [retention](/guide/messaging/retention).

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Duplicate `POST /orders` | The access steps run, then the stored response is returned without entering the dispatch; a different payload returns 409 |
| Relay resends after a crash | Same message ID; the consumer completes it as a duplicate |
| Consumer redelivery after commit | Inbox record found; completed without running the handler |
| Same ID, different payload | Rejected as `IdConflict` |
| Handler writes outside the inbox transaction | Can repeat; make the write idempotent |
| Inbox record deleted before a replay | The message is handled again; keep the window longer than the horizon |
| Gateway call repeated after a crash | Same `IdempotencyKey`; a provider that honours it returns the first result |

Duplicates are visible. `sinew.duplicates` counts duplicates detected by the inbox (`sinew.layer=consumer`) and by the saga runtime (`saga`). `sinew.idempotency.requests` counts HTTP and executor replays with the outcome `replayed`. See the [metrics reference](/reference/metrics).

## Testing

Deliver the same message twice with the same ID and assert that the effect happened once. The store conformance kit runs the inbox and receipt cases against every store.

## Limits and security considerations

- **Stored results are not encrypted.** `IdempotentExecutor` stores the bytes your work function returns, as returned. It does not use the message key provider, and it does this even when the message that caused the work was encrypted. Anyone who can read the receipt table can read the results. Encrypt inside the work function, or return no personal data (return an ID and look the data up). An opt-in result protector may be added after 1.0; it does not exist now.
- **Keys can appear in exception messages.** Exceptions from the executor include the correlation and receipt keys. If a key is a business identifier, check what your logging does with exception text.
- **A receipt expires with its window.** After the window (24 hours by default), the same key runs the work again.

## Related

- [Durable messaging](/guide/durability/)
- [Idempotency receipts](/guide/durability/idempotency-receipts)
- [HTTP bindings and idempotency keys](/guide/http)
- [Sagas](/guide/sagas)
- [Quarantine](/guide/durability/quarantine)
- [Consumer host design](/design/consumer-host)
