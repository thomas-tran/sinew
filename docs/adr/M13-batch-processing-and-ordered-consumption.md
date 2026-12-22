---
title: "M13: Batch processing and ordered consumption"
description: Decision on batch handlers and subscriptions and on ordered consumption by key.
type: design
area: messaging
verified: 0e051d9
---

# M13: Batch processing and ordered consumption

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory transport, with property tests. Not verified: any real broker, ordering across processes. Not built: ordered batches, item-level reject, the `[Batch]` attribute.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. Ordering is verified on the in-memory transport only · **Roadmap:** 2.1 (batch processing), 2.2 (partitioned sequential messaging) · **Scope:** `Sinew.Messaging` (consumer, hosting, telemetry, transport contracts), `Sinew.Transport.InMemory`, `Sinew.Testing.Conformance`, the guide pages [Batch processing](/guide/messaging/batch-processing) and [Ordered processing](/guide/messaging/ordered-processing)

## Context

[ADR M3](/adr/M3-consumer-host) and [M10](/adr/M10-consumer-lifecycle-and-failure-policies) gave the consumer a per-message path: validate, dedupe, handler in one transaction, commit, hook, settle. Two needs do not fit it.

- Work whose cost is per call (bulk insert, index update) needs many messages in one handler call. It must still dedupe and settle per message, or one bad message ruins a hundred.
- Messages of one key (an order, a SKU) must run one at a time in order, with other keys in parallel, and a message that fails must not be overtaken by the next message of its key. [ADR M2](/adr/M2-outbox-ordering) fixed the sending side; the receiving side has no ordering.

## Invariants

1. A message is never completed unless its inbox record committed with its effects.
2. One failing message does not cause its neighbours to be retried for ever or rejected.
3. Settlement stays per message and needs no batch support from a transport.
4. An ordered subscription never starts on a transport that cannot order.
5. No later message of a key runs before an earlier one that is still waiting for a retry.

## Decisions: batch processing

### 1. Atomic unit: the batch, not the message

Options:

| Option | Effects | Cost |
|---|---|---|
| A. One transaction per message inside a batch call | A failure affects one message | The handler cannot do one bulk write, which is the reason to batch |
| **B. One transaction per batch, rerun alone on failure (chosen)** | The bulk write is one statement; a failure rolls back everything | A failing batch costs up to N extra handler runs |
| C. One transaction per batch, no isolation | Cheapest | One poison message fails the batch for ever |

B is chosen with `IsolateFailures` (default true). Without isolation (C) is available, and every message then gets the same failure. A batch of one is its own isolation. Inbox records are inserted in message-ID order, so two batches that overlap lock in the same order and cannot deadlock; a conflict on an ID rejects that message alone.

### 2. Settlement per message

The sink holds each transport call open until its batch finishes, then returns that message's own decision. A duplicate completes without reaching the handler. A contract with no batch handler is rejected as `NoHandler`. `OnSucceeded` and `OnFailed` run per message; a failing hook retries only that message. `RejectMessageException` rejects only when the handler ran for one message, because in a larger batch it cannot name the item. An item-level reject channel is not built.

### 3. Telemetry: one span with links, not a span per message

One `process` span per batch, a new root with a link to each message's producer context, tagged with the message count. Per-message spans would multiply span volume by the batch size and show little a metric does not; outcomes are counted in `sinew.consumer.handled`. The cost is that a message's trace has no child span for its handling, only a link from the batch span. The log scope per message inside a batch is not set.

### 4. Size limits by transport capability

`TransportCapabilities.MaxBatchSize` (nullable, init-only so existing constructions compile). A batch receiver holds `MaxSize x MaxConcurrentBatches` messages unsettled, so the host fails at start if that exceeds the limit. Storage Queues sets none: its 32 per poll is the adapter's choice. Setting `SubscriptionOptions.MaxInFlight` on a batch subscription is refused, because the receiver's in-flight count is derived.

### 5. Batches are per tenant, leases are renewed

A handler runs as one tenant's workload caller, so the sink keeps one open batch per tenant. Amended 2026-12-23: the host checks `[Access]` on the contract once per batch before it calls the handler. It reads the attribute from the type at startup, because a contract with only a batch handler has no generated route (threat model F19). One loop (`LeaseKeeper`) renews the leases of all held messages. It is separate from the consumer's hook renewal, which is unchanged.

## Decisions: ordered consumption

### 6. Where order is enforced

| Option | Notes |
|---|---|
| A. Trust the transport to order, do nothing in the consumer | Fails on a retry: abandoned messages return late and are overtaken |
| B. Release a retried message to the broker and rely on sessions or partitions | Works only where the broker guarantees redelivery order, which none here is verified to do |
| **C. A per-key queue in the consumer process that retries in place (chosen)** | Needs a transport that delivers a key to one receiver in order; works the same on every such transport |

C is `OrderedMessageSink`, wrapped around the consumer. It takes its place in line synchronously, so arrival order is kept. A retry decision waits the policy's delay on the `TimeProvider` while holding the key, then runs again with the delivery count raised, until the policy rejects or the message succeeds. This is also how failure policies keep working: the policy sees delivery counts rise and can give up. The cost is that a parked key holds receiver slots while it waits, and a policy that never gives up parks the key for ever. That is stated, not capped, because skipping a message would break the order the setting promises.

### 7. Consumer failure and the hold

If the consumer throws instead of deciding, the message is unsettled and the broker redelivers it later. Releasing the key at once lets a message that arrives before the redelivery run first. This was found by a property test, not predicted: with random failures, a later message of a key finished before an earlier one. The sink now keeps a hold on the key: its other messages are sent back until the failed message returns, which goes first, or `RetryMaxDelay` has passed. The expiry is a compromise: without it a message the broker dead-letters would block its key for ever. Within the expiry, a transport that redelivers later than that can still be overtaken.

### 8. Fail at startup

The host requires `TransportCapabilities.Ordering != None` for an ordered subscription and passes `SubscriptionDescriptor.Ordered`. Storage Queues declares `None` and also throws in its own `CreateReceiverAsync`. Refused at configuration: ordered with a batch subscription (a batch handles messages together), and ordered with `FailurePolicies.BrokerManaged` (the broker would redeliver late). A new conformance case, `CK_T06`, requires an adapter either to refuse an ordered subscription with `NotSupportedException` or to deliver in send order with several in flight.

### 9. The in-memory transport

It declares `SingleActiveConsumer`. An ordered queue has one receiver; another receiver on it, ordered or competing, fails to start. After a sink failure the receiver takes nothing until all deliveries in flight have returned, so redelivery restores position order. Alternatives: refuse `Ordered` (then tests of ordered hosts need a fake broker) or accept it and ignore it (then the tests would pass without proving anything). The cost is a pause that includes other keys' deliveries; it affects only the failure path of a test and development transport.

### 10. Relay side

No change was needed for order. The key-to-shard hash is stable, a shard is claimed in commit order, and a partial send gives back only the rows after the first failure. This is now covered by a property test with random failures, relay switches and shard counts. Two limits are recorded instead of fixed: scheduled messages go by due time, and the relay never sets `SenderDescriptor.Ordered`.

## Consequences

- Sinew's order guarantee is per consumer process or active consumer. Scaling out an ordered subscription needs a broker that routes one key to one receiver.
- A failing batch or a parked key uses more handler runs or receiver slots. Both are visible in `sinew.batch.isolations`, `sinew.ordered.retries` and `sinew.ordered.wait`.
- Public API added: `IBatchHandler<T>`, `MessageBatch<T>`, `BatchItem<T>`, `BatchOptions`, `SubscribeBatch`, `MessageConsumerOptions.IsolateBatchFailures`, `SubscriptionOptions.OrderedByKey`, `TransportCapabilities.MaxBatchSize`, one conformance case. Nothing has shipped, so no compatibility cost.

## Not built, and not verified

- An item-level reject from a batch handler; ordered batches; per-message spans; generator discovery of `IBatchHandler<T>` (registration is explicit).
- `[Batch]` and `[Dedupe]` attributes named in the roadmap.
- Ordering across several consumer processes, which depends on the transport.
- Setting `SenderDescriptor.Ordered` from the relay, and `MaxBatchSize` for Storage Queues.
- Any real broker; the Service Bus adapter is on another branch and was not tried. Native AOT of the new code (`Sinew.Messaging` is already marked compatible, and the new code uses no reflection, but no publish was run here). Any benchmark of batching or ordering cost.

## Risks accepted and how each is mitigated

Accepted on 2026-12-07. 
| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| Ordering is verified only on the in-memory transport | The host refuses ordered subscriptions on a transport that declares `OrderingModel.None` (Storage Queues), so order is never promised where it cannot hold. Conformance case CK-T06 holds every transport to "refuse or deliver in send order". A random-key, random-failure property test (150 iterations) found a real overtaking bug during the build, now fixed | Service Bus sessions stay unverified until the emulator run in ADR M12 |
| The relay never sets `SenderDescriptor.Ordered`, so a session transport does not get the flag | Order per key still holds through shard and commit order, and the Service Bus transport takes ordering from the destination mapping, so no adopter is unprotected. A relay property test is mutation-checked | Setting the flag from the host is a listed follow-up |
| A message scheduled for later does not hold back a same-key message that is due sooner | A test covers it and the guide states it, so it is a documented rule, not a surprise. Ordered users avoid mixing delayed and immediate messages on one key | Mixed use on one key is not ordered |
| A custom retry-forever policy parks its key and holds slots for ever | The built-in policies always end. Skipping the message would break the order the user asked for, so the behaviour is deliberate. `sinew.ordered.retries` and `sinew.ordered.wait` make a parked key visible | The operator must alert on those metrics |
| The fault hold (`RetryMaxDelay`) trades overtaking against blocking | It is a named setting with the trade-off in the guide, and it defaults to the retry maximum so it matches the policy | A broker that redelivers later than the hold can still be overtaken |
| A failing batch costs up to N+1 handler runs, and a database outage multiplies it | Isolation is a setting (`IsolateFailures`, on by default), so a user with expensive handlers turns it off. The inbox makes the reruns safe | The cost is real while the database is down. A circuit breaker is not built |
| Batch size is checked against `MaxBatchSize`, which Storage Queues leaves unset | An oversize batch is refused at host start where a limit is declared. Storage Queues' 32 per poll is an adapter choice, so an unset limit means a smaller effective batch, not loss | Declaring 32 is a follow-up |
