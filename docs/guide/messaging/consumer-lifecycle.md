---
title: Consumer lifecycle
description: The fixed order of consumer processing, hooks, failure policies, store-less consumers and quarantine.
type: guide
area: messaging
verified: 5457b84
---

# Consumer lifecycle

::: info Status
Built and tested in memory, and for quarantine also against PostgreSQL: the ordered lifecycle, `OnSucceeded` and `OnFailed`, failure policies, store-less consumers, settlement details, and quarantine with replay. Also built, with [retention](/guide/messaging/retention): an audit record of who replayed or discarded a message, deleting resolved records, and quarantine in the EF Core store. The [circuit breaker](#pause-during-an-outage) is built and tested in memory. Not built: parking an ordering key behind a retried message. Nothing here ran against a real broker; the Azure Storage Queues behaviour tests ran against Azurite and the Service Bus ones against a fake client. Decisions: [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies), accepted on 2026-12-07.
:::

A consumer handles each delivery in a fixed order, and you can hook into it, change what happens when it fails, run it without a database, and keep the messages it refuses. This page covers those four things.

## The order

For each delivery the consumer does these steps, and the transport settles last.

1. **Validate.** The wire profile reads the envelope, the contract allowlist and the decoder check it, and a handler must exist for the type. A failure rejects the message and is never retried, because the input will not change.
2. **Dedupe.** The inbox records the message ID in the handler's transaction. A message seen before skips the handler.
3. **Handler.** Your `IEventHandler<T>` runs in that transaction, which also holds anything it stages.
4. **Commit.**
5. **`OnSucceeded`.** Runs after the commit, with no transaction open.
6. **Settle.** The transport completes, abandons or rejects the message.

No user code runs after step 6. The consumer returns its decision and the transport acts on it; the consumer never settles a message itself.

A throw in the handler, in the commit or in `OnSucceeded` goes to the [failure policy](#failure-policies). If the result is an abandon or a reject, `OnFailed` runs first, then the transport settles.

## Hooks

<<< @/../samples/DocSamples/Lifecycle.cs#subscribe-with-hooks{csharp}

`OnSucceeded` is where you tell a downstream system the message is done. Because it runs after the commit, a failure in it cannot roll back the handler's work. It also means the handler's effects are already visible when the hook runs. If the hook throws, the message is not completed and the failure policy decides what happens, so the broker delivers it again.

On that second delivery the inbox reports a duplicate and the handler does not run, but the hook does, with `IsDuplicate` set. Skipping it would lose the hook for ever whenever the first delivery committed and then failed in the hook. The cost is that a hook runs at least once and must tolerate a repeat. `IdempotencyKey` is the same on every delivery of one message to one consumer; use it as the key of whatever the hook writes.

`OnFailed` sees the stage that failed (`Validation`, `Handler` or `OnSucceeded`), the exception if there was one, the delivery count, and the decision the consumer is about to hand to the transport. It cannot change the decision. If it throws, the exception is logged and counted and the decision stands: the hook reports something already decided, and a failing report must not decide the message's fate.

Exception messages can quote payload content, so only the exception type name is passed on to the broker, as the `exception.type` property of the settlement.

### Lease renewal while a hook runs

The consumer asks the transport to extend the message lock once when a hook starts and then every `HookLeaseRenewInterval` (10 seconds by default). A failed request is logged and does not fail the hook. A transport that cannot extend a lock ignores it.

The limit is the transport's. Azure Storage Queues stops extending at its `MaxLeaseRenewal`. A hook that runs longer loses the message to another receiver, and the hook runs again there. No interval prevents that; keep hooks short, and make them safe to repeat.

## Settlement details

A settlement decision can carry a description and a dictionary of properties:

| Where | What happens to them |
|---|---|
| In-memory transport | Recorded on `Settlements` and, for a reject, on `Rejected` |
| Azure Service Bus | A reject dead-letters the message with the reason and description, and the properties are added to it |
| Azure Storage Queues | Dropped. The transport has no dead-letter queue and a rejected message is deleted, so this is a reason to turn quarantine on |

A transport that can record them overrides `IReceivedMessage.SettleAsync`. The default implementation calls the existing complete, retry and reject methods, so an existing transport keeps working.

If the lock is already lost when the transport settles, that is counted (`sinew.consumer.lease.lost`) and logged, not thrown. The broker has redelivered the message or will.

## Failure policies

A failure policy decides what to do with a delivery whose handler or `OnSucceeded` hook threw. Set one per subscription.

| Policy | What it does | Use it when |
|---|---|---|
| `ExponentialRetry` (the default) | Retries with a delay that doubles per delivery, then rejects as `RetriesExhausted` | The broker does not retry on its own |
| `BrokerManaged` | Gives the message back with no delay, counts nothing, calls `OnFailed` once | A broker or platform owns retries and dead-lettering |
| `Custom` | Your function decides | Different exceptions need different treatment |

<<< @/../samples/DocSamples/Lifecycle.cs#exponential-retry{csharp}

With no policy set, a subscription behaves as it did before: `ExponentialRetry` built from `MaxDeliveryAttempts`, `RetryBaseDelay` and `RetryMaxDelay`. Setting a policy ignores those three.

Use `BrokerManaged` when something else already retries. A platform that retries and a framework that retries multiply: five attempts on each side is twenty-five runs of the handler.

<<< @/../samples/DocSamples/Lifecycle.cs#broker-managed{csharp}

::: warning
Sinew counts no attempts under `BrokerManaged`. If the broker has no maximum delivery count, a message that always fails is delivered for ever. Set the limit on the broker.
:::

A custom policy gets the consumer name, the envelope, the delivery count, the stage and the exception:

<<< @/../samples/DocSamples/Lifecycle.cs#custom-policy{csharp}

A policy does not see refusals: an unknown contract, an ID that arrived with a different payload, a `RejectMessageException`. Those are final. A policy may be called concurrently and must not keep unguarded state. If it throws, the exception reaches the receiver, nothing is settled, and the broker redelivers the message.

`ExponentialRetry` counts the broker's delivery count, so it is only as exact as that count. On Azure Storage Queues the count is the dequeue count, which increases when a lock expires as well as when a handler fails.

## Pause during an outage

When a database or a remote service is down, every message fails. The failure policy retries each one, and after `MaxDeliveryAttempts` it rejects messages that have nothing wrong with them. A circuit breaker stops receiving instead, so the messages wait in the broker with their attempts unspent.

<<< @/../samples/DocSamples/Lifecycle.cs#circuit-breaker{csharp}

It is off until you set it. The values shown are the defaults.

- **What counts.** A delivery fails when its handler, its `OnSucceeded` hook or the message store threw. Refused messages, `RejectMessageException` and duplicates do not count. Set `ShouldCount` to count only some exceptions, such as those of one remote service.
- **When it opens.** At least `MinimumDeliveries` ended within `SamplingDuration` and `FailureRatio` of them failed. The host then stops the receiver, waits for the handlers in flight, and receives nothing for `BreakDuration`.
- **When it closes.** The receiver starts again on its own. The first delivery that succeeds closes the breaker; the first that fails opens it for another `BreakDuration`. The host reacts to that failure by stopping the receiver, and messages that arrive before it has stopped are still handled. Each pause can therefore cost a few attempts.
- **What you see.** `ReceiversHealthCheck` is degraded, not unhealthy, because a restart of the process would not help. `sinew.receiver.running` is 0, `sinew.receiver.pauses` counts the pauses, and log events 324 and 325 mark the start and end.

Each instance of a service counts its own deliveries and pauses alone. In a batch subscription every message of a failed batch counts, so choose `MinimumDeliveries` above the batch size. The breaker needs the receivers of `UseHost()`: it does nothing in an Azure Functions worker, where the platform delivers.

## Consumers without a store

A consumer that has no database, such as a processor that only calls other services, does not need a message store.

<<< @/../samples/DocSamples/Lifecycle.cs#storeless{csharp}

With `UseMessageStore = false`:

- No transaction opens and no inbox record is written. The only protection against a duplicate is that the handler is idempotent. `Dedupe` must be the default or `DedupeStrategies.HandlerIsIdempotent`, and either one means exactly that. Any other strategy is refused when you configure the subscription, because it writes through a transaction this consumer does not have.
- `ConsumeContext.Transaction` and `StageAsync` throw an `InvalidOperationException` that names the consumer and the setting. So does any work the handler starts through the dependency injection scope that needs the store. Nothing reaches the outbox.
- `OnSucceeded` still runs, and `IsDuplicate` is always `false`, because the consumer cannot tell.
- Quarantine cannot be turned on: there is nowhere to write the record.

## Quarantine and replay

A rejected message is deleted by some brokers and dead-lettered by others. Either way, the content is easier to lose than to keep. With `QuarantineRejected` on, the consumer writes every message it rejects to the message store before the transport settles it.

<<< @/../samples/DocSamples/Lifecycle.cs#quarantine-subscription{csharp}

What is kept: the consumer name, tenant, message ID (empty if the envelope could not be read), reason code, description, delivery count, the payload exactly as received (a message refused as `Oversize` keeps no payload), and the headers and broker properties. An encrypted payload stays encrypted in the table; a payload that is plaintext on the wire is plaintext in it. Give the table the access control you give the outbox.

How it behaves:

- Only a reject is quarantined. A message that will be retried is not.
- The record is written after `OnFailed`, in a transaction of its own. The handler's work has already rolled back.
- If the write fails, the exception reaches the receiver and the message is **not** rejected. The broker redelivers it and the consumer tries again. A message is not lost because the safeguard failed.
- A message rejected twice is recorded once while its first record is active. A redelivery after a crash between the write and the settlement therefore adds nothing.
- Other messages are not blocked. The consumer returns after a reject and the next message is handled.
- The store must support quarantine: the in-memory, PostgreSQL and EF Core stores do (the schema script of the EF Core store creates the `quarantine` table). Turning the setting on with a store that does not fails when the host starts, with the consumer's name in the message.
- The same record format, reason codes and operator commands are described on the [quarantine](/guide/durability/quarantine) page.

### Listing, replaying and discarding

`QuarantineService` is registered in dependency injection.

<<< @/../samples/DocSamples/Lifecycle.cs#operate-quarantine{csharp}

`ReplayAsync` runs the stored message through the consumer that rejected it, with the same wire profile, allowlist, dedupe and handler, and the delivery count restarted at 1. It returns one of:

| Outcome | Meaning |
|---|---|
| `Handled` | The consumer completed it. The record is now `Replayed` |
| `StillFailing` | The consumer still rejects or fails it. The record stays active |
| `NotFound`, `NotActive` | No such ID, or already replayed or discarded |
| `UnknownConsumer` | This service has no subscription with that consumer name. The record stays active |
| `Unreadable` | The stored envelope was written by a newer version, or is damaged. Discard it, or replay it with a newer version |
| `Released`, `AlreadyInOutbox` | Only for an [outbox row the relay parked](/guide/durability/quarantine#outbox-rows), which is put back in the outbox instead of being handled |

A replay resolves the record in the same transaction as the handler's work, so the record says `Replayed` exactly when that work committed. A discard or another replay that resolves the record first makes this replay return `NotActive` without running the handler. A message the inbox already holds is acknowledged without running the handler again and the record is resolved; with `HandlerIsIdempotent` the handler runs again. A consumer without a message store has no transaction to resolve the record in, so for it the record is resolved after the handler ran. The consumer's hooks run on a replay as on a delivery.

`DiscardAsync` gives a message up. The record stays, as `Discarded`.

## Limits

- Resolved records are deleted only if you set `ResolvedQuarantine` in [retention](/guide/messaging/retention). Active records are never deleted.
- `QuarantineService` checks no caller. To reach it from outside the process, map `MapSinewQuarantine` behind an authorization policy and use the `sinew quarantine` commands, both described on the [quarantine](/guide/durability/quarantine#command-line-and-endpoints) page, or wire the service to a tool you control and authorise it.
- The actor is whatever string you pass. `QuarantineService` records it with the time and the outcome (and the note, for a discard) on the record, and logs it. It does not authenticate it: pass the identity your endpoint verified, and authorise the call yourself.
- The circuit breaker is per instance and per subscription. It is not shared between instances, and the relay has none: a shard backs off instead.
- Quarantine does not park an ordering key. A message that is retried keeps its place in the broker's order, as before.
- The tests use the in-memory transport and stores, and PostgreSQL in a container for the store. Service Bus settlement was tested against a fake client and the emulator, not a real namespace.

## Metrics

| Metric | Attribute | Meaning |
|---|---|---|
| `sinew.consumer.hook.failures` | `sinew.hook`: `on-succeeded`, `on-failed` | A hook threw |
| `sinew.quarantine.added` | `sinew.reason` | A rejected message was written to quarantine |
| `sinew.quarantine.resolved` | `sinew.resolution`: `replayed`, `discarded` | An operator resolved a record |
| `sinew.consumer.lease.lost` | transport tags | A lock was lost before settlement |

The full list is in the [metrics reference](/reference/metrics).
