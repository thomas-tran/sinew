---
title: Lightweight sagas
description: Write and wire a lightweight saga with the messaging runtime.
type: guide
area: messaging
verified: 5457b84
---

# Lightweight sagas

::: info Status
Built and tested in memory and on PostgreSQL. Tested on .NET 10 and .NET 11. Not verified against a real broker. Handler authoring is on [sagas](/guide/sagas).
:::

A saga coordinates a short business process across services: it reacts to messages, keeps a small state, sends commands and compensates on failure. Handlers are plain synchronous methods with no I/O. The runtime loads the state, runs the handler, then saves the state and stages the outgoing messages in one transaction. Long, branching or human-in-the-loop processes belong in a workflow engine; see [workflows](/guide/workflows).

Design background is in [saga design](/design/sagas). The examples use a checkout flow with payment, stock and shipping steps.

## Write a saga

A saga is a class derived from `Saga<TState>`. `State` derives from `SagaState`, which carries the instance `Id` and the stored `Version`. `Send`, `Publish`, `Schedule` and `Complete` do nothing when called; they record an effect that the runtime applies after the handler returns, in the same transaction as the state. That is what makes running a handler again after a conflict safe.

<<< @/../tests/Sinew.Messaging.Tests/Checkout/CheckoutSaga.cs#checkout-saga{csharp}

Handlers guard on their own state. Replies from different services arrive in any order, so the saga above voids a payment that is authorized after the order was cancelled, ignores a timeout after confirmation, and starts compensation once.

## Register it

There is no scanning and no generator. A `SagaDefinition` lists the saga name, its source-generated state codec, the correlation of each message and the handlers:

<<< @/../tests/Sinew.Messaging.Tests/Checkout/CheckoutSaga.cs#checkout-definition{csharp}

Then subscribe it. The consumer host runs the saga's receiver like any other subscription: it restarts a receiver that dies, reports it to the `receivers` health check, drains it on stop, and lets `QuarantineService` replay its rejected messages.

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#subscribe-sagas{csharp}

`SubscribeSagas` was added after `1.0.0`. With `1.0.0`, or in a process without the consumer host, register the saga on a `MessageConsumer` and run the receiver yourself. `OrderSagaService` in the [Aspire shop](/guide/samples/aspire-shop), which was written for the `1.0.0` packages, still does that:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#wire-saga{csharp}

- Put every saga that reads one queue in one `SubscribeSagas` call, by calling `Add` once for each. A consumer rejects the timeout of a saga it does not have.
- A definition that needs services, such as settings, is added with `sagas.Add(services => ...)`. `sagas.Configure(...)` changes `SagaOptions` for the sagas of the subscription.
- A saga subscription handles only the messages its sagas declare. Other contracts on the destination are rejected as having no handler.
- `StartedBy` creates an instance when none exists. `Handles` runs on existing instances only.
- Correlation is a function that returns a string. The runtime combines it with the tenant and the saga name, so two tenants with the same order ID never share an instance.
- Register the saga timeout message (wire name `sinew.saga-timeout`, `SagaContracts.TimeoutWireName`; the C# type is internal) with `SinewMessagingBuilder.AddSagaTimeouts(destination)` (or `ContractRegistryBuilder.AddSagaTimeouts(destination)` when you build the registry yourself) when any saga declares a timeout, and make the destination one the saga's consumer listens on. A service has one timeout destination, and `SubscribeSagas` fails the host start when it is not the one a saga with a timeout reads.
- `SagaHost.Register` throws `InvalidOperationException` for a saga that has a `Timeout` but no `OnTimeout` handler, or whose timeout contract is not registered, instead of failing when the first instance starts.
- A stored state that is the JSON value `null` fails the message with `InvalidOperationException` instead of being replaced by a new state. The record is left as it is.
- A saga name is part of the storage key. Do not rename it once instances exist.

## Handling one message

1. The consumer begins the transaction and writes its dedupe record ([consumer and inbox](/guide/messaging/consumer-and-inbox)).
2. The saga is loaded by key. With no instance: a `StartedBy` message creates one (state `Id` is a UUIDv7, version 0); any other message follows the not-found path below.
3. A message ID already in the instance's `RecentMessageIds` (the last 32) is a duplicate and is skipped, counted as `sinew.duplicates` with `sinew.layer=saga`. This protects sagas whose consumer uses `HandlerIsIdempotent`.
4. The handler runs and records its effects.
5. The saga record is written first: insert for a new instance, update with the loaded version otherwise. The store writes version plus one.
6. Only then are the effects staged. A version conflict therefore throws before anything else is in the transaction, and the runtime reloads and runs the handler again, up to `SagaOptions.ConflictRetries` (3) times, counting `sinew.saga.conflicts`. After that the exception reaches the consumer, which rolls back and retries the message later.

Some stores report a conflict only when the transaction commits (the in-memory store does when two transactions race). That case also ends in a consumer retry, and the redelivered message sees the new state.

## Timeouts

When `SagaDefinition.Timeout` is set, starting an instance stages a saga timeout message due after that time. Its ID is stored on the saga record. The timeout carries the saga ID and a generation. When it arrives, it is discarded as stale (`sinew.saga.timeout.stale`) unless the instance exists, is active and has the same ID and generation. A valid timeout runs the `OnTimeout` handler and is not rescheduled; use `Schedule` in the handler for a new timer.

Completing the saga cancels the staged timeout with `CancelStagedAsync`. If the relay already claimed it, the cancellation finds nothing and the generation check discards the timeout when it arrives.

## Completion and tombstones

`Complete()` marks the instance completed and sets `PurgeAfter` to now plus `SagaDefinition.Retention` (7 days). The record stays loadable. A late message runs the handler against the tombstone's state (`sinew.saga.late_messages`), so a payment authorized after the order was cancelled can be voided. `Complete` on a completed instance changes nothing. `IMessageStore.PurgeSagasAsync` deletes tombstones past their purge time. The consumer host's maintenance loop calls it (see [consumer host](/guide/messaging/consumer-host)); without `UseHost()` you call it yourself. Keep retention at least as long as the consumer's dedupe retention.

## Not found

A non-starter message that finds no instance may have overtaken its starter, which travels on another route, or may have arrived after the tombstone was purged.

- Within `SagaOptions.NotFoundRetryWindow` (2 minutes, measured from the message time) the consumer retries it with backoff (`sinew.saga.not_found` with `result=retried`).
- After the window, a `NotFound<T>` handler on the definition runs. It gets a `SagaNotFoundContext` that can `Send` and `Publish` in the transaction that records the dedupe entry (`result=ignored`). Checkout uses it to void a payment that arrives after purge.
- Without a `NotFound<T>` handler the message is rejected as `SagaNotFound` (`result=quarantined`; the message is parked in quarantine only when the subscription sets `QuarantineRejected`).

## Metrics

`sinew.saga.started`, `sinew.saga.completed`, `sinew.saga.timeouts`, `sinew.saga.timeout.stale`, `sinew.saga.conflicts`, `sinew.saga.late_messages` and `sinew.saga.not_found`, all with the tag `sinew.saga` (the saga name). A message whose write conflicts and is run again inline is counted once, not once per attempt. See the [metrics reference](/reference/metrics#sagas-scheduling-and-recurring-messages).

## Not built yet

- The source generator and analyzers SNW0401 (no I/O in saga handlers) and SNW0402 (correlation property on every message). Handlers are checked by convention only.
- `Reply`, which addresses the reply-to header of the handled message.
- Preservation of unknown state members across versions (put `[JsonExtensionData]` on your state if you need it), state schema upgrades and `Supersedes`.
- The `sinew.saga.active` gauge and the single-writer mode.
- Saga correlation as the ordering key of subscriptions. Concurrency is handled by the version check alone.
