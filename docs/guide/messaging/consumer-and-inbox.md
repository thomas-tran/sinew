---
title: Consumer and inbox
description: How a consumer receives, deduplicates, handles and settles a message with the inbox.
type: guide
area: messaging
verified: 5457b84
---

# Consumer and inbox

::: info Status
Built and tested in memory and on PostgreSQL. Tested on .NET 10 and .NET 11. Not verified against a real broker. Decision records: [ADR M3](/adr/M3-consumer-host), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

A `MessageConsumer` receives envelopes from a transport, validates and decodes them, removes duplicates, runs your handler in one store transaction, and tells the transport how to settle the message. Design background is in [consumer host](/design/consumer-host) and [idempotent delivery](/guide/durability/idempotency).

Most services do not build a consumer by hand: `Subscribe` on the messaging builder does it and starts the receiver ([consumer host](/guide/messaging/consumer-host)). This page shows the manual wiring, which is also what tests use.

## Wire a consumer

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#wire-consumer{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#subscribe{csharp}

The handler gets the decoded message, a `ConsumeContext` and a cancellation token. `context.StageAsync` stages a follow-up message in the same transaction, with causation set to the handled message and correlation and tenant carried over. `context.Transaction` is the store transaction, for writing business data. With PostgreSQL it is a `PostgreSqlStoreTransaction` that exposes the connection ([PostgreSQL message store](/guide/stores/postgresql-message-store)).

Handlers are registered by message type with `Handle<T>`; one handler per type per consumer. The consumer name is part of the dedupe key, so two consumers handle the same message independently.

## What happens to one message

1. The envelope is parsed and the payload checked and decoded ([envelope and contracts](/guide/messaging/envelope-and-contracts)). A failure rejects the message with the reason code and the handler never runs.
2. A message whose type has no handler is rejected as `NoHandler`. A message that is past its expiry is rejected as `Expired` at the first step.
3. A transaction begins and the dedupe strategy runs inside it.
4. The handler runs. On success the transaction commits (dedupe record, business writes and staged messages together) and the message completes.
5. If the handler or the commit throws, everything rolls back and the message is retried later.

| Outcome | Settlement |
|---|---|
| Handled | Complete |
| Duplicate | Complete, without running the handler. Counts `sinew.duplicates` with `sinew.layer=consumer`. |
| Same ID, different payload | Reject `IdConflict` |
| Handler failed, attempts left | Retry later after `RetryBaseDelay` doubling per delivery up to `RetryMaxDelay` (1 s to 30 s) |
| Handler failed on delivery `MaxDeliveryAttempts` (5) | Reject `RetriesExhausted` |
| Receiver cancelled while handling | The cancellation propagates; the broker redelivers |
| Handler throws `RejectMessageException` | Reject with the exception's reason, no retry |

A rejected message is settled as a reject. Service Bus dead-letters it, Azure Storage Queues deletes it and the in-memory transport records it. Set `MessageConsumerOptions.QuarantineRejected` to keep a copy in the message store for replay; see [consumer lifecycle](/guide/messaging/consumer-lifecycle#quarantine-and-replay). `OnSucceeded` and `OnFailed` hooks and the other failure policies are on that page too.

## Dedupe strategies

`MessageConsumerOptions.Dedupe` is an `IDedupeStrategy`.

- `DedupeStrategies.Inbox` (default) inserts `(tenant, consumer, message ID)` into the inbox table inside the handler's transaction. The record commits with the handler's effects, so a crash between handling and acknowledging cannot lead to a second run. A concurrent duplicate waits for the first transaction to finish and then sees its result.
- `DedupeStrategies.HandlerIsIdempotent` keeps no record. Every delivery runs the handler. Use `ConsumeContext.IdempotencyKey`, which is the same on every delivery of a message to a consumer, as the key of an upsert or of a provider's idempotency header.
- `DedupeStrategies.InboxAcceptingChangedPayload` keeps the inbox but replaces the stored record when the same message ID arrives with a different payload, so the message is handled again. The default refuses it as `IdConflict`.
- A custom strategy implements `BeginAsync` and returns proceed, duplicate or id-conflict.

The inbox holds a record per handled message and keeps it until you turn on inbox [retention](/guide/messaging/retention) (`RetentionOptions.Inbox`, at least one hour). Size the table for your volume until then.

## Metrics

`sinew.consumer.handled` (tags `sinew.consumer`, `sinew.outcome`: `success`, `duplicate`, `retry`, `rejected`) and `sinew.duplicates` (tags `sinew.layer`, `sinew.consumer`). See the [metrics reference](/reference/metrics#consumer).
