---
title: Consumer host design
description: "Design of the consumer host: receive loops, validation, dedupe, ordering, settlement and shutdown."
type: design
area: messaging
verified: 5457b84
---

# Consumer host design

::: info Status
Built and tested in memory (and for stores on PostgreSQL): the hosted relay, receivers and maintenance, delivery to `IEventHandler<T>` with a workload caller, the fixed delivery order (validate, deduplicate, handle, commit, hook, settle), failure policies and the two hooks, store-less consumers, quarantine with replay and audit, batch subscriptions (`IBatchHandler<T>`, registered by the generated module or by you), ordering by key inside one process (`OrderedByKey`), receiver supervision and restart, backlog and receiver health, retention, and a bounded drain on stop. Tested on .NET 10 and .NET 11. Not verified against any real broker. Not built: offset-based and share-group receive loops and `IPartitionAwareSink`, weighted fair queueing across tenants, lane and buffer limits, a store-backed parked-key table and poison policies, offset watermarks and checkpoint stripes, rebalance hand-off with fencing, the tenant catalog check, a circuit breaker, handler lease renewal on plain subscriptions, and every `Sinew:Consumer:*` configuration key. The sections under "Design record, not built" describe those and were not verified against the code. Where this page and the [guides](/guide/messaging/consumer-host) differ, the guides and the code win. Decision records: [ADR M3](/adr/M3-consumer-host), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies), [ADR M13](/adr/M13-batch-processing-and-ordered-consumption), [ADR M14](/adr/M14-retention-and-receiver-supervision).
:::

The consumer host receives messages from transports, checks them before any handler runs, runs handlers with their duplicate-detection record in one transaction, keeps per-key order within one process, and lets the transport settle with the broker only after commit. It is the receiving half of the effectively-once guarantee.

## Responsibilities

Built:

- Run one receiver per subscription, restarted when its delivery loop dies, with a bounded drain on stop.
- Check the envelope and payload (size, contract allowlist, content type, expiry, encryption) before the payload is decoded.
- Write the dedupe record (an inbox row) in the handler's transaction, or none for a handler declared idempotent.
- Dispatch to the handlers through the normal pipeline with a `Workload` caller whose identity is the consumer, never the originating user.
- Apply a failure policy to a handler failure, run the lifecycle hooks, and write rejected messages to quarantine.
- Keep one message at a time per (tenant, ordering key) inside one process, with the key held through in-process retries.
- Hand batches to `IBatchHandler<T>` in one transaction.

Not built: see [Design record, not built](#design-record-not-built).

## Non-goals

- Broker-specific features outside the SPI (for example Service Bus message deferral). Adapters may use them internally.
- Stream processing (windows, joins). Use Flink or Kafka Streams.
- Shedding durable messages. Overload on the consumer side becomes back-pressure, never loss ([admission control](/design/admission-control)).

## Context

The host sits between transport receivers and the dispatcher (see the [component architecture](/design/#component-map)). The first diagram shows one delivery, and the second shows how per-key order is kept on the send and receive sides. The inbox and quarantine tables are defined in [message store schema](/design/message-store-schema); offset checkpoints and a parked-key table are not built.

![Sequence of one delivery: the transport delivers an envelope, the consumer records an inbox row, runs the handler, commits and completes; a refused message is quarantined when quarantine is on and settled as retry later or reject.](/diagrams/02c-consume-sequence.svg)

<DiagramInteractive name="02c-consume-sequence" />

**Reading the diagram.** Read it top to bottom. Steps 1 to 6 are the success path. Steps 7 and 8 are the failure path and replace step 6. The one thing to take away: the inbox row, the handler's writes and the follow-up messages it stages commit together at step 5, so a redelivered message finds the inbox row at step 2 and the handler does not run again.

1. **Transport to Consumer.** Delivers the envelope. Delivery is at least once.
2. **Consumer to message store.** Begins a transaction and records the inbox row for this consumer and message ID. A duplicate with the same payload skips steps 3 to 5; the same ID with another payload is refused as `IdConflict`.
3. **Consumer to Handler.** Runs the handler with the transaction, on the first delivery only.
4. **Handler to message store.** Writes its effects and stages follow-up messages in the same transaction.
5. **Consumer to message store.** Commits the inbox row, the effects and the staged rows. This is the atomic point.
6. **Consumer to Transport.** Returns `Complete` as the settlement decision, and the transport settles the message.
7. **Consumer to message store (refused message).** Writes the quarantine row, when the subscription has `QuarantineRejected` on.
8. **Consumer to Transport (refused or failed message).** Returns `RetryLater` with a delay, or `Reject` with a reason code, and the transport settles the message.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Transport | Nothing | Envelope unreadable, contract unknown, payload undecodable: steps 7 and 8 |
| 2 | Consumer, store | Nothing yet | Store outage: the broker redelivers |
| 3 to 4 | Handler, store | Nothing yet | Handler throws: the failure policy picks step 8 |
| 5 | Consumer, store | Inbox row, effects, staged rows | Commit failure: nothing applies |
| 6 | Consumer, transport | Broker settlement | Lock lost: the broker redelivers and the inbox row makes it a no-op |
| 7 to 8 | Consumer, store, transport | Quarantine row | A failure here is not swallowed, so the broker redelivers |

![Data flow of per-key order: the stager picks a shard from the ordering key, the outbox keeps rows in commit order, one relay holds each shard lease, the transport hands one key to one receiver, and the OrderedMessageSink runs one message per key at a time before the consumer. A host start check refuses a transport that cannot order.](/diagrams/07-partitioned-sequential-processing.svg)

<DiagramInteractive name="07-partitioned-sequential-processing" />

**Reading the diagram.** Read it left to right. Each box is a step that a message with an ordering key passes through; the arrows are labelled with what moves. The box at the bottom, with the security style, is a start-up check and not part of the message flow. The one thing to take away: order is kept in two separate places, the send side (one shard, one relay, commit order) and the receive side (one lane per key), and it only holds end to end when the transport also delivers one key to one receiver.

| Step | Source | What happens | Sink |
|---|---|---|---|
| Stager | The contract's ordering key and the tenant | A stable hash picks the shard, so one key always uses one shard | An outbox row with its shard |
| Outbox | The staging transaction | The row gets its sequence at commit, so sequence order is commit order | The relay's claim |
| Relay | The outbox | One lease holder per shard sends the rows in sequence order | The transport |
| Transport | The relay | Delivers one key to one receiver in order, when its capabilities say it can (the host checks only that `Ordering` is not `None`) | The sink |
| OrderedMessageSink | The receiver | Keeps one lane per tenant and key: one message at a time, other keys in parallel, a retry keeps its key | The consumer |
| Host start check | The transport's declared ordering | Refuses to start an `OrderedByKey` subscription on `OrderingModel.None` | A start-up error |


## What the built host does

### Contracts

The host implements `IMessageSink` from the [transport SPI](/design/transport-spi):

```csharp
public interface IMessageSink
{
    ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct);
}
```

Adapters may call `OnMessageAsync` concurrently, up to `SubscriptionDescriptor.MaxInFlight`, in receive order. `MessageConsumer` returns the final `SettlementDecision` (`Complete`, `RetryLater` or `Reject`) and the transport settles the message after the call returns, so no user code runs after settlement. An exception from the sink means the consumer failed before it could decide, and the broker redelivers. Cancellation is not a failure: it is rethrown with nothing committed.

### Envelope and payload checks

A refused message is rejected with a reason code and, when `QuarantineRejected` is on, written to quarantine first. Nothing is retried, because the input will not change. The checks run in this order:

1. The wire profile reads the envelope. A missing or malformed required attribute gives `InvalidEnvelope`.
2. Payload length at most `MessageSerializerOptions.MaxPayloadBytes` (default 1 MiB), else `Oversize`.
3. The contract (wire name and version) is in this service's allowlist, else `UnknownContract`. No type name from the wire is resolved.
4. The content type matches the one the contract is read as, else `UnsupportedContentType`.
5. The expiry has not passed, else `Expired`.
6. A contract that requires encryption must arrive encrypted, else `EncryptionRequired`. An encrypted payload needs a known key (`UnknownKey`) and must authenticate against its associated data (`DecryptFailed`).
7. The payload decodes with the contract's codec, else `DecodeFailed`.
8. A handler exists for the type, else `NoHandler`.
9. The dedupe check, in the handler's transaction: the same ID with another payload is `IdConflict`.

The envelope and encryption details are in [envelope and codecs](/design/envelope-and-codecs). Access control for the `Workload` caller runs in the pipeline's access stage like any dispatch; a denial is a handler failure and goes to the failure policy.

### Handler transaction and dedupe

For one message (batches are below):

1. Begin a transaction on the message store. A store-less consumer (`UseMessageStore` false) opens none and runs the handler on every delivery.
2. Claim the dedupe record. The inbox strategy (the default) records `(tenant, consumer, message_id)` with a payload hash. A concurrent duplicate waits for the first attempt to finish.
3. Already recorded with the same payload hash: a duplicate. Commit nothing (a replay commits only its claim), count `sinew.duplicates` with layer `consumer` and return `Complete`. Recorded with a different hash: `IdConflict`, unless the subscription uses `InboxAcceptingChangedPayload`, which runs the handler again and replaces the stored payload hash.
4. Run the handler. Messages it stages join the same transaction.
5. Commit.
6. Run the `OnSucceeded` hook, if any, with the transaction closed. It is at least once.
7. Return `Complete`.

If the process dies between 5 and 7, the message is redelivered, step 3 finds the record and the message is completed as a duplicate. `DedupeStrategies.HandlerIsIdempotent` skips the record: every delivery runs the handler, and `ConsumeContext.IdempotencyKey` is stable across redeliveries for the handler's own use.

### Failure policy and hooks

A handler or hook exception goes to the subscription's `IFailurePolicy`. The default is exponential retry: `MaxDeliveryAttempts` 5, `RetryBaseDelay` 1 s doubling, `RetryMaxDelay` 30 s, rejecting as `RetriesExhausted` when the delivery count reaches the limit. `FailurePolicies.BrokerManaged` settles every failure as `RetryLater` with no delay and leaves the limit to the broker; `FailurePolicies.Custom` wraps your own function. The `OnFailed` hook runs before the transport settles a retry or a rejection and cannot change the decision. A rejection is quarantined after the hook when `QuarantineRejected` is on. If the quarantine write fails, the exception goes to the receiver and the broker redelivers, so a poison message is never dropped without a record.

### Ordering by key

`OrderedByKey` wraps the consumer in `OrderedMessageSink`. It keeps one lane per (tenant, ordering key): one message at a time, other keys in parallel. A place in line is taken synchronously, before the first await, so messages run in the order the transport called. A `RetryLater` decision does not return to the broker: the sink waits out the delay in process, with the key held, and runs the message again with a higher delivery count, so nothing behind it overtakes it. If a message throws instead (the broker will redeliver it), the messages queued behind it are sent back unhandled, and later arrivals of that key are bounced until the failed message returns or 30 s (`RetryMaxDelay`) pass. The sink counts each message it bounces, by key and message ID, and gives the consumer the broker's delivery count minus those bounces (never below 1), because the broker counts a bounce as a delivery and a limit on attempts would otherwise reject the message early. The count is dropped when the message settles and after an hour, and it is in memory: another instance, or a restart, sees the broker's full count. Unordered messages (no ordering key) go straight to the consumer. The host refuses to start an `OrderedByKey` subscription on a transport that declares `OrderingModel.None`, and the builder refuses `OrderedByKey` together with a batch subscription or with `FailurePolicies.BrokerManaged`. Holding order across processes needs the transport to deliver one key to one receiver, such as Service Bus sessions. The sink keeps no limit on lanes or waiting messages.

### Batch subscriptions

`SubscribeBatch<T>` takes `BatchOptions`: `MaxSize` (100), `MaxWait` (one second, counted from the first message), `MaxConcurrentBatches` (1), `IsolateFailures` (true) and a lease renew interval (10 s). A batch holds messages of one tenant, because a handler runs with one tenant's caller. `BatchingMessageSink` holds each transport call until its batch is handled and returns that message's own decision, so the transport settles per message. One transaction holds the inbox record of every message (taken in message-ID order), the handler's writes and the staged messages. Messages the inbox already holds are completed without reaching the handler. If the handler or the commit throws, the batch rolls back; with isolation on, each message then runs alone in its own transaction, so only the one that fails goes to the failure policy. Without isolation every message gets the same failure. The receiver must hold `MaxSize` times `MaxConcurrentBatches` messages, and the host refuses to start when that exceeds `TransportCapabilities.MaxBatchSize`.

### Lease renewal

The host renews message leases while a hook runs (every `HookLeaseRenewInterval`, 10 s) and while a message waits in an ordered lane or a batch. It does not renew the lease while a plain, unordered handler runs; the adapter's own lock handling applies. A failed renewal is logged and the next tick tries again: the handler's token is not cancelled. A lock that is lost is counted by the adapter and the broker redelivers.

### Receiver supervision and shutdown

Each receiver is supervised. When an adapter reports that its delivery loop died (`IFaultReportingReceiver`), the host replaces the receiver after a delay that starts at `ReceiverRestartMinDelay` (1 s) and doubles after each failed attempt and each restart, up to `ReceiverRestartMaxDelay` (1 min). The delay returns to the minimum when the receiver had run at least `ReceiverHealthyAfter` (1 min) before it died. `ReceiversHealthCheck` reports unhealthy while a receiver waits to be replaced. On stop, the host calls `IReceiver.StopAsync` on every receiver with `DrainOptions(ShutdownTimeout, RetryUnfinished: true)`, `ShutdownTimeout` 25 s by default. Keep it below the host's `HostOptions.ShutdownTimeout`. When the host runs out of time, a second stop with no wait cancels the handlers still running; their transactions roll back and the broker redelivers.

The generic host does not stop its services after a failed or cancelled start; it only disposes them. Disposing a hosted service therefore ends its loop. The relay and the periodic loops are cancelled and not waited for. The receivers are stopped with no drain time, and the container waits for that before it disposes the transport and the store. A failure to stop a receiver is logged (event 322) and does not fail the disposal.

### Quarantine

The built quarantine service replays and discards rejected messages and records who resolved each one, when and how ([ADR M16](/adr/M16-quarantine-operator-endpoints-and-cli)).

### Failure behaviour

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Crash before commit | Broker redelivers (lock expiry) | Handler runs again | No effect without its dedupe record |
| Crash after commit, before settle | Redelivery; the inbox record is found | Completed as a duplicate | Effect applied once |
| Concurrent duplicates | Unique inbox key | The second waits, then sees a duplicate | One effect |
| Same ID, different payload | Payload hash mismatch | Rejected as `IdConflict` (quarantined when on) | IDs are not reused |
| Hostile or malformed payload | Checks before decoding | Rejected with a reason code | No type resolved from the wire |
| Quarantine write fails | Exception from the sink | The broker redelivers | No rejection without a record |
| Store unavailable | Transaction error | Failure policy retries; the broker redelivers | No settle without commit |
| Host fails to start, or its start is cancelled | The host disposes its services without stopping them | Disposal cancels the loops and stops the receivers with no wait | No background work outlives the host |
| Receiver loop dies | `IFaultReportingReceiver.Faulted` | Receiver replaced with backoff | Receiving resumes without a host restart |

### Metrics

| Metric | Type | Meaning |
|---|---|---|
| `sinew.consumer.handled` | Counter | Tags `sinew.consumer`, `sinew.outcome`: success, duplicate, retry, rejected |
| `sinew.consumer.duration` | Histogram (s) | Envelope checks, handler and commit |
| `sinew.consumer.in_flight` | UpDownCounter | Deliveries being handled |
| `sinew.consumer.backlog` | Gauge | Approximate source depth, only for transports that implement `IBacklogReportingReceiver` |
| `sinew.consumer.hook.failures` | Counter | Tag `sinew.hook`: on-succeeded or on-failed |
| `sinew.duplicates` | Counter | Tags `sinew.layer`, `sinew.consumer` |
| `sinew.quarantine.added` | Counter | Tag `sinew.reason` |
| `sinew.quarantine.resolved` | Counter | Tag `sinew.resolution` |
| `sinew.ordered.retries`, `sinew.ordered.interrupted`, `sinew.ordered.wait` | Counter, counter, histogram | In-process retries, messages sent back behind a failed one, wait time behind the key |
| `sinew.batch.size`, `sinew.batch.wait`, `sinew.batch.duration`, `sinew.batch.isolations` | Histograms and counter | Batch size by close reason, added latency, handler time, isolation runs |
| `sinew.receiver.running`, `sinew.receiver.restarts`, `sinew.receiver.pauses` | Gauge, counters | Receiver state, replacements and circuit breaker pauses |

Each delivery gets a `process` span linked to the producer context from `traceparent`. Validation failures are logged with the reason code and message ID, never the payload. The full list is in the [metrics reference](/reference/metrics).

## Design record, not built

Everything below is the earlier design. None of it is in the code, and it is kept as the record of what was intended. The built host differs as described above.

### Not built: responsibilities

- Receive loops for offset-based transports (Kafka consumer groups) and share groups in the consumer host, and `IPartitionAwareSink` for them. The Event Hubs transport keeps its positions itself and hands the host one message at a time ([ADR M20](/adr/M20-azure-event-hubs-transport)).
- Weighted fair queueing across tenants, and limits on lanes, buffered messages per key and concurrency per tenant.
- Order-preserving retry across restarts by parking keys in the store.
- Contiguous offset watermarks for key-parallel processing on ordered logs.
- Rebalance hand-off with fencing, and a tenant catalog check on receive.
- `PauseListener`. The circuit breaker was built later, on `SubscriptionOptions` ([consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage)).

### Not built: configuration keys

None of the `Sinew:Consumer:*` keys named in the sections below exist (`MaxConcurrency`, `MaxConcurrencyPerTenant`, `MaxActiveKeys`, `MaxBufferedPerKey`, `MaxBufferedParked`, `LaneIdleTimeout`, `InMemoryRetryMaxDelay`, `MaxOffsetSpan`, `CheckpointStripes`, `DrainTimeout`, `MaxDepth`, `Fairness:CostModel`, `Dedupe:*`). The built options are on `SubscriptionOptions`, `BatchOptions`, `MessagingHostOptions` and `RetentionOptions`. The inbox is kept until `RetentionOptions.Inbox` says otherwise; the default keeps every record.

### Not built: metrics proposed by the design

`sinew.consumer.lag`, `sinew.ordering.active_keys`, `sinew.ordering.parked_keys`, `sinew.consumer.key_blocked`, `sinew.consumer.hot_key`, `sinew.consumer.lease.lost`, `sinew.consumer.fenced` and `sinew.consumer.checkpoint.lock_wait` are not emitted.

### Not built: extra validation

The design also validated that the ID parses as a GUID (IDs are opaque strings now), the tenant against a catalog (`TenantNotAllowed`), a JSON depth limit (`Consumer:MaxDepth`), a route-level `AccessDenied` quarantine and a business-key dedupe (`[Dedupe(Key = ...)]`). A fence check in the handler transaction (`Fenced`) is also not built.

### Keyed scheduler

```text
enqueue(msg):
  if msg.key is null: tenantPool[msg.tenant].push(msg); signal; return
  lane = lanes.get(msg.tenant, msg.key)
  if lane is null:
      if lanes.count >= MaxActiveKeys and not evictIdleLane(): await laneFreed   # back-pressure to the adapter
      lane = lanes.create(msg.tenant, msg.key)
  if lane.state in (ParkedInStore, Blocked): writeParked(msg); settleAfterCommit(msg); return
  if lane.queue.count >= MaxBufferedPerKey: pauseSource(msg.partition or shard); await space
  lane.queue.push(msg)
  if lane.state == Idle: lane.state = Ready; tenants[msg.tenant].ready.enqueue(lane)

dispatch loop (while inFlight < MaxConcurrency):
  t = tenant with ready work, inFlight < MaxConcurrencyPerTenant, minimum virtual start time
  item = t.ready.dequeue()            # round-robin across t's lanes, interleaved with t's unordered pool
  t.virtualTime = max(t.virtualTime, systemVirtualTime) + cost(item) / t.weight
  run(item.head) on the worker pool; item.state = Running

on success(lane): lane.queue.pop(); lane.state = queue empty ? Idle : Ready (re-enqueue at tail)
on failure(lane, error): apply error policy (next section)
```

- **Weighted fair queueing** is start-time fair queueing: each tenant's virtual time advances by `cost / weight` per message, where weight comes from the tenant catalog (default 1). `cost` is 1, or the route's EWMA handler duration when `Consumer:Fairness:CostModel = Duration`. A large seller cannot starve small ones, and an idle tenant does not bank credit.
- **Eviction.** A lane is evictable when it is `Idle` and has been inactive for `Consumer:LaneIdleTimeout`. Under pressure, the least recently used evictable lane goes first. `ParkedInStore` and `Blocked` lanes are never evicted; their keys stay in the parked-key set.
- **Back-pressure.** Every buffer is bounded. When full, the host stops pulling: settlement-based adapters stop receiving; offset-based adapters pause the partition.

### Order-preserving retry and parking

Error actions come from the route's policy ([error handling](/guide/handlers/error-handling)). On an ordered route, the failing message's key never lets a later message overtake it.

| Action | Lane effect |
|---|---|
| `RetryInline(n)`, `RetryWithCooldown(...)` | Lane stays `Running`; the message is retried in place. Other keys continue |
| `Requeue()` | Not allowed on ordered routes (SNW0302), because requeueing to the back of the queue breaks per-key order. Unordered routes only |
| `ThenSchedule(n, backoff)`, delay ≤ `Consumer:InMemoryRetryMaxDelay` and buffered ≤ limit | Lane becomes `Retrying`; a timer re-runs the head. Later messages for the key wait in the lane. Settlement-based: leases renewed. Offset-based: offsets stay incomplete |
| `ThenSchedule`, longer delay or buffer over limit | Persist: in one transaction, write the head as a scheduled retry (`due_at` with jitter), move the lane's buffered messages to the parked table in order, and set the key's park marker. Then settle all of them with the broker (or mark offsets complete). Lane becomes `ParkedInStore` |
| `PauseListener(d)`, `CircuitBreaker` | Whole subscription stops receiving for `d`; lanes keep state |
| `Quarantine()`, `Discard()` | Head is removed; on ordered routes the poison policy decides what happens to the key |

Draining a parked key:

1. The scheduled retry becomes due and is delivered back to this subscription from the store (not through the broker).
2. On success, the host processes the key's parked rows in `seq` order, each in its own transaction (handler, dedupe record, delete parked row).
3. When no parked rows remain, it deletes the park marker in the same transaction as the last row, and the lane returns to normal intake.

While a key is `ParkedInStore`, new arrivals for it are written to the parked table behind the existing rows, never handed to the handler. Only the current owner of the key's partition or shard touches the key, so the lane is the serialization point. On assignment, the new owner loads the parked-key set before processing its first message.

Invariant: for a key K, handler effects are committed in the order the messages were received, regardless of retries, parking or restarts.

### Poison policies

When the retry budget is exhausted on an ordered route:

- **`OnPoison.ParkKey`** (default): the head is quarantined with `RetriesExhausted`, the key becomes `Blocked`, later messages accumulate in the parked table, and `consumer.key_blocked` fires an alert. An operator either redrives the quarantined message (it is re-inserted at the head of the key; success drains the key) or skips it (`quarantine discard`, audited), which releases and drains the key.
- **`OnPoison.SkipAndContinue`**: the head is quarantined and the key is released immediately; parked rows drain.

Unordered routes always quarantine and continue.

### Contiguous watermark commit

Per partition, the tracker keeps `W`, the lowest offset not yet completed, and a set `C` of completed offsets above `W`.

```text
complete(o):            # called after the handler transaction commits
  C.add(o)
  while C.contains(W): C.remove(W); W = W + 1

checkpoint merge (inside the handler transaction, for offset o):
  UPDATE offset_checkpoint
  SET watermark = GREATEST(watermark, @proposedW),
      completed = compact(completed ∪ {@o}, GREATEST(watermark, @proposedW))
  WHERE consumer = @c AND topic = @t AND partition = @p AND stripe = @s AND generation = @gen
```

- `@proposedW` is the tracker's `W` at the time the transaction begins. Because `complete` runs only after commit, `@proposedW` never claims an offset whose effects are not committed.
- Updates are **monotone merges**: the watermark only grows and the set only gains offsets above it. Overwriting instead would let a transaction that began earlier erase an offset committed by a later one, and that offset would be reprocessed after a restart.
- `compact` drops offsets below the new watermark and encodes the rest as run-length ranges, usually under 100 bytes.
- On assignment, the owner reads all stripes for the partition, seeks to the minimum stripe watermark and skips offsets the checkpoint marks complete.

**Stripes.** All key-parallel handler transactions of one partition update the same checkpoint row, which serializes their commits on that row lock. `Consumer:CheckpointStripes` (default 1) splits the row: a message's stripe is `hash(key) mod S`, and each stripe's watermark is the lowest incomplete offset among the offsets that belong to that stripe. On restart, a message at offset `o` with stripe `s` is skipped if `o < W[s]` or `o ∈ C[s]`. Raise stripes when `consumer.checkpoint.lock_wait` shows contention.

**Span limit.** If `highest delivered offset − W` exceeds `Consumer:MaxOffsetSpan`, the partition is paused. Long retries on one key therefore move to the parked table (marking their offsets complete) instead of holding the watermark.

### Rebalance drain handoff with fencing

Revocation (Kafka cooperative rebalance, Event Hubs ownership change, or a shard lease being released):

1. Stop feeding new messages from the revoked partition or shard into lanes.
2. Wait for in-flight handlers up to `Consumer:DrainTimeout`; they commit normally.
3. Cancel what is left; those transactions roll back.
4. Persist any in-memory retries for the partition as parked rows, so the next owner sees the park markers.
5. Commit the broker offset (advisory) and release the shard lease.
6. Drop the partition's lanes and tracker.

Assignment:

1. Bump the generation on the partition's checkpoint stripes: `UPDATE offset_checkpoint SET generation = @gen WHERE ... AND generation < @gen`. `@gen` is the Kafka group generation or the shard lease's fencing token. The update waits for row locks held by the old owner's in-flight transactions.
2. Load the parked-key set.
3. Seek and start.

A former owner that commits late fails the `generation = @gen` (or fence) condition, so its whole transaction, effects included, rolls back. With the inbox strategy, the unique index has the same effect: of two transactions for one message, one inserts and the other finds a duplicate.

## Open questions

- Default poison policy for ordered routes: the built host retries in process and rejects as `RetriesExhausted`; a parked-key policy is not built.
- Whether Service Bus sessions should park keys in session state instead of a parked table when the session ID equals the ordering key.
- Whether handler lease renewal should be added for plain subscriptions.
