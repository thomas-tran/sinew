---
title: Consumer host design
description: "Design of the consumer host: receive loops, validation, dedupe, ordering, settlement and shutdown."
type: design
area: messaging
verified: af13b92
---

# Consumer host design

::: info Status
Built and tested in memory (and for stores on PostgreSQL): hosted relay, receivers and maintenance, delivery to `IEventHandler<T>`, graceful drain, lease takeover, the ordered lifecycle with hooks and failure policies, store-less consumers, quarantine with replay and audit, batch subscriptions, ordering by key inside one process (`OrderedByKey`), retention and receiver restart. Not built: weighted fair queueing across tenants, a store-backed parked-key table, offset watermarks, rebalancing hand-off, and a circuit breaker. Those sections are design intent and were not verified against the code. Where this page and the [guides](/guide/messaging/consumer-host) differ, the guides and the code win. Decision records: [ADR M3](/adr/M3-consumer-host), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies), [ADR M13](/adr/M13-batch-processing-and-ordered-consumption), [ADR M14](/adr/M14-retention-and-receiver-supervision).
:::

The consumer host receives messages from transports, validates them before any deserialization, runs handlers with their duplicate-detection record in one transaction, keeps per-key order with a keyed scheduler, and settles with the broker only after commit. It is the receiving half of the effectively-once guarantee.

## Responsibilities

- Run one receive loop per subscription, adapted to the transport's settlement model (per-message settlement, offsets, or share groups).
- Validate the envelope (size, required attributes, contract allowlist, tenant scope, expiry) before the payload is deserialized.
- Establish the `Workload` caller context and dispatch through the normal pipeline.
- Write the dedupe record (inbox row, offset checkpoint or business key) in the handler's transaction, or none for declared idempotent handlers.
- Schedule work with one lane per active key, round-robin across keys and weighted fair queueing across tenants.
- Keep order on retries by parking keys, in memory and then in the store's parked table.
- Commit contiguous offset watermarks for key-parallel processing on ordered logs.
- Keep leases alive for long handlers, hand partitions and shards off cleanly on rebalance, and drain on shutdown.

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
6. **Consumer to Transport.** Settles the message as `Complete`.
7. **Consumer to message store (refused message).** Writes the quarantine row, when the subscription has `QuarantineRejected` on.
8. **Consumer to Transport (refused or failed message).** Settles as `RetryLater` with a delay, or as `Reject` with a reason code.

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
| Transport | The relay | Delivers one key to one receiver in order, when its capabilities say it can | The sink |
| OrderedMessageSink | The receiver | Keeps one lane per tenant and key: one message at a time, other keys in parallel, a retry keeps its key | The consumer |
| Host start check | The transport's declared ordering | Refuses to start an `OrderedByKey` subscription on `OrderingModel.None` | A start-up error |


## Data structures and contracts

The host implements `IMessageSink` (and `IPartitionAwareSink` for offset-based transports) from the [transport SPI](/design/transport-spi):

```csharp
public interface IMessageSink
{
    ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct);
}

public interface IPartitionAwareSink : IMessageSink
{
    ValueTask<IReadOnlyList<PartitionStart>> OnPartitionsAssignedAsync(
        IReadOnlyList<PartitionAssignment> assigned, CancellationToken ct);
    ValueTask OnPartitionsRevokingAsync(
        IReadOnlyList<PartitionAssignment> revoked, CancellationToken ct);
}
```

Adapters may call `OnMessageAsync` concurrently, up to `SubscriptionDescriptor.MaxInFlight`, in receive order. Invariant: the host enqueues a message into its lane synchronously, before `OnMessageAsync` first yields. Concurrent calls therefore preserve receive order per key.

The host returns `SettlementDecision.Deferred` for messages it accepted into the scheduler and settles them later through `IncomingEnvelope.Received` (`IReceivedMessage.CompleteAsync`, `RetryLaterAsync`, `RejectAsync`, `RenewLeaseAsync`). It returns a final decision directly only for messages rejected during validation.

### In-memory structures

| Structure | Contents | Bound |
|---|---|---|
| `Lane` | Ordering key, tenant, FIFO of pending messages, state (`Idle`, `Running`, `Retrying`, `ParkedInStore`, `Blocked`), last activity | `Consumer:MaxBufferedPerKey` messages |
| Lane table | `Dictionary<LaneKey, Lane>`; `LaneKey` = (tenant, ordering key) | `Consumer:MaxActiveKeys` lanes |
| Tenant queue | Weight, virtual time, ready lanes (round-robin), in-flight count | `Consumer:MaxConcurrencyPerTenant` |
| Offset tracker (per partition) | Watermark `W`, completed-offset set above `W` (ring bitmap), generation | `Consumer:MaxOffsetSpan` offsets |
| Parked-key set | Keys with rows in the parked table, loaded on assignment | Unbounded in store; compact set in memory |

Unkeyed messages do not get a lane. They go to a per-tenant unordered pool and do not count towards `MaxActiveKeys`.

## Algorithms

### Receive loop by transport type

| Type | Transports | Loop |
|---|---|---|
| Per-message settlement | Service Bus, RabbitMQ, Amazon SQS, Google Pub/Sub, Dapr, database queues, durable-local (MQTT QoS 1 when the deferred adapter ships) | Adapter receives with prefetch, calls the sink; settles each message after commit (`Complete`), on transient failure (`RetryLater`) or on invalid input (`Reject`) |
| Offset-based | Kafka consumer groups, Event Hubs | One poll loop per consumer; partitions assigned by the group; messages fed to the keyed scheduler in offset order; the offset tracker computes the watermark. With the offset-checkpoint strategy the watermark is committed in the handler's transaction; broker offset commits are advisory, for lag tooling |
| Share groups | Kafka share groups (4.2+) | Per-record acquire with a delivery count; settle with accept, release or reject; renew the record lock for long handlers. No ordering, so the host rejects ordered routes on share-group subscriptions at startup. Inbox dedupe only |

The poll loop and handler execution are decoupled on offset-based transports: the loop keeps polling (with paused partitions when buffers are full), so `max.poll.interval.ms` (5 min default) is not breached by a long handler.

### Envelope validation (before deserialization)

Each step rejects into quarantine with a reason code and settles with `Reject` (or marks the offset complete). Nothing is retried, because the input will not change.

1. **Size.** Payload length ≤ the route's `MaxMessageBytes` (claim-check references are fetched only after step 4). Reason `Oversized`.
2. **Required attributes.** CloudEvents `id`, `source`, `specversion` (`1.0`) and `type` present and well-formed; `id` parses as a GUID. Reason `Malformed`.
3. **Expiry.** If the `expiry` extension is in the past, quarantine as `Expired` (architecture 7.3: expired messages are never dropped silently).
4. **Contract allowlist.** (`type`, `dataschema` version) must be in the manifest's consumer allowlist for this subscription. No type names are read from the wire. Reason `UnknownContract`.
5. **Content type.** `datacontenttype` must match a registered codec for that contract. Reason `UnsupportedContentType`.
6. **Tenant scope.** The tenant extension must be one the workload identity may serve, and the tenant must be `Active` in the catalog. Unknown or suspended tenant: `TenantNotAllowed`. A tenant in `Moving` status is not quarantined; the message is settled with `RetryLater` ([multi-tenancy](/design/multi-tenancy)).
7. **Decryption** for `[Encrypted]` contracts, with the message ID, type and tenant as associated data. Reason `DecryptionFailed`.
8. **Deserialization** with the source-generated codec, a maximum depth (`Consumer:MaxDepth`, 64) and string length limits. Reason `DeserializationFailed`.

Consumer authorization (route policy for the `Workload` caller) runs in the pipeline's access stage. A transport-consumed route must accept `Workload` callers; the `[Access]` default `User | Service | Workload` does, and startup fails for a consumed route whose `Callers` exclude it; a denial quarantines with `AccessDenied` and is not retried. Decisions are cached per (workload identity, route, tenant).

### Handler transaction and dedupe

For one message (batches in [Batch handlers](#batch-handlers)):

1. Begin the unit of work on the tenant's store.
2. If the subscription is shard-owned (sharded publishing), check the fence: `SELECT 1 FROM leases WHERE resource = @r AND fencing_token = @t FOR SHARE`. A miss aborts with `Fenced`. The shared lock makes a new owner's acquisition wait for in-flight transactions to finish.
3. Claim the dedupe record:
   - **Inbox:** `INSERT INTO inbox (tenant_id, consumer, message_id, payload_hash, processed_at) VALUES (...) ON CONFLICT DO NOTHING`. On SQL Server, a plain insert that treats duplicate-key errors 2601 and 2627 as "already present". Inserting first means a concurrent duplicate blocks on the unique index until the first transaction ends.
   - **Business key:** the same, with the `[Dedupe(Key = ...)]` value in place of the message ID.
   - **Offset checkpoint:** nothing yet (step 6).
   - **Handler is idempotent:** nothing.
4. If the record already existed: read its `payload_hash`. Equal: duplicate, commit nothing, settle `Complete`, count `duplicates{layer="consumer"}`. Different: quarantine as `IdConflict` (a message ID never carries different content).
5. Run the pipeline and handler. Outgoing messages are staged in the outbox of the same transaction.
6. Offset checkpoint only: merge this offset into the partition's checkpoint row (see [Contiguous watermark commit](#contiguous-watermark-commit)), conditioned on the current generation.
7. Commit.
8. Settle with the broker (`CompleteAsync`), or mark the offset complete in the tracker.

Settlement always follows commit. If the process dies between 7 and 8, the message is redelivered, step 4 finds the record, and it is settled as a duplicate (architecture section 11).

When the dedupe record cannot commit with the effects (for example a Cosmos DB write outside the record's partition, or a DynamoDB transaction over 100 items), the handler must be declared `HandlerIsIdempotent`, and startup lists the route.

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

### Lease renewal for long handlers

A renewal timer runs per in-flight message at half the lease duration and calls `IReceivedMessage.RenewLeaseAsync`.

| Transport | Lease | Behaviour |
|---|---|---|
| Service Bus | Peek-lock (max 5 min per lock) | Renew lock repeatedly |
| Amazon SQS | Visibility timeout | `ChangeMessageVisibility`, up to 12 h in total |
| Google Pub/Sub | Ack deadline | Modify ack deadline |
| Kafka share groups | Record lock (30 s default) | Renew |
| RabbitMQ | `consumer_timeout` (30 min default; enforced on quorum queues from 4.3) | Not renewable; startup warns when `[Timeout]` exceeds it |
| Kafka consumer groups, Event Hubs | Poll interval, not per message | Poll loop keeps running; no renewal needed |

If a renewal fails, the host cancels the handler's token. The transaction rolls back and the message is redelivered (`lease_lost` metric). Handler `[Timeout]` cancellation counts as a transient failure.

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

### Batch handlers

`[Batch(MaxSize, MaxWaitMilliseconds)]` handlers receive `ReadOnlyMemory<TEvent>`:

1. The batcher collects ready messages for the route, per tenant (one authorization decision per batch), until `MaxSize` or `MaxWaitMilliseconds`.
2. On ordered routes a batch may hold several messages of one key, in order, but never a message of a parked or blocked key.
3. One transaction: bulk dedupe insert (table-valued parameter on SQL Server, `COPY` or multi-row insert on PostgreSQL), handler, one checkpoint merge.
4. On failure, the batch is split in two and the halves are retried in order (first half first), recursively, until the failing message is isolated. That message gets the route's error policy; later messages of its key are parked.

### Graceful shutdown

1. On `IHostApplicationLifetime.ApplicationStopping`, call `IReceiver.StopAsync(drain)` on every receiver: stop receiving new messages.
2. Drain in-flight work for up to `Consumer:ShutdownTimeout` (keep it below the host's `HostOptions.ShutdownTimeout`).
3. Persist in-memory retries as parked rows; settle unfinished settlement-based messages with `RetryLater` (no delay) so they are redelivered quickly.
4. Commit advisory offsets; release shard leases.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Crash before commit | Broker redelivers (lock expiry, rebalance) | Handler re-runs | No effect without its dedupe record |
| Crash after commit, before settle | Redelivery; dedupe record found | Settled as duplicate | Effect applied once |
| Concurrent duplicates (two consumers) | Unique index on inbox key | Second blocks, then sees duplicate | One effect |
| Same ID, different payload | Payload hash mismatch | Quarantine `IdConflict` | IDs never reused |
| Lease lost mid-handler | Renewal fails | Token cancelled, rollback, redelivery | No double effect |
| Late commit by former partition owner | Generation or fence condition fails | Transaction rolls back | One owner's effects per offset |
| Hot key blocks a partition | Span limit reached | Key moved to parked table; partition resumes | Other keys progress; key order kept |
| Poison message on ordered route | Retry budget exhausted | `ParkKey` (alert) or `SkipAndContinue` | No silent reordering or loss |
| Too many active keys | `MaxActiveKeys` reached, nothing evictable | Back-pressure; receive paused | Bounded memory |
| Restart with parked keys | Parked-key set loaded on assignment | New messages queue behind parked rows | Per-key order across restarts |
| Hostile payload | Validation before deserialization | Quarantine with reason | No untrusted type resolution |
| Database unavailable | Transaction errors | `ThenSchedule` cannot persist: lanes stay in memory, receive paused, circuit opens | No settle without commit |

## Performance considerations

- The happy path allocates one pooled buffer per message (payload bytes from the adapter) and one deserialized message; lanes are pooled objects.
- Key-parallel consumption lets one partition use `MaxConcurrency` handlers; the cap on a single key is one message per handler duration.
- Offset checkpoints cost one row update per transaction, shared by all messages in a batch; inbox costs one insert per message, bulk-inserted for batches.
- Design targets (to validate): Kafka consumer with offset checkpoint, batch 500: ≥ 50,000 msg/s per instance for a simple handler; T2 p99 commit to consumer commit ≤ 250 ms.
- Scheduler operations are O(1) per message except the tenant pick, which is O(log T) over tenants with ready work (a min-heap on virtual time).

## Configuration

| Key (`Sinew:Consumer:*`) | Default | Notes |
|---|---|---|
| `MaxConcurrency` | 64 per subscription | Handlers in flight |
| `MaxConcurrencyPerTenant` | 16 | Noisy-neighbour cap |
| `MaxActiveKeys` | 10,000 per subscription | Lanes in memory |
| `MaxBufferedPerKey` | 100 | Before the source pauses |
| `MaxBufferedParked` | 10,000 | Total in-memory waiting messages before persisting to the parked table |
| `LaneIdleTimeout` | 30 s | |
| `InMemoryRetryMaxDelay` | 30 s | Longer delays persist |
| `MaxOffsetSpan` | 10,000 | Per partition |
| `CheckpointStripes` | 1 | |
| `DrainTimeout` | 10 s | Keep below the broker's session or poll timeouts |
| `ShutdownTimeout` | 25 s | Below `HostOptions.ShutdownTimeout` (30 s) |
| `MaxDepth` | 64 | JSON depth |
| `Fairness:CostModel` | `Count` | `Count` or `Duration` |
| `Dedupe:Default` | `Inbox` (T1–T2), `OffsetCheckpoint` on ordered logs at T3–T4 | `Dedupe:RetentionDays` 7 |

## Observability

| Metric | Type | Meaning |
|---|---|---|
| `sinew.consumer.lag` | Gauge | Per partition: high watermark minus `W`; per queue: broker depth |
| `sinew.consumer.handled` | Counter | Tag `outcome`: success, duplicate, retry, quarantined |
| `sinew.consumer.duration` | Histogram | Handler plus commit |
| `sinew.ordering.active_keys` | Gauge | Lanes in memory |
| `sinew.ordering.parked_keys` | Gauge | Keys with park markers |
| `sinew.consumer.key_blocked` | Counter | Poison under `ParkKey`; alert |
| `sinew.consumer.hot_key` | Gauge | Top keys by queued messages (bounded) |
| `sinew.consumer.lease.lost` | Counter | |
| `sinew.consumer.fenced` | Counter | Late commits rejected |
| `sinew.consumer.checkpoint.lock_wait` | Histogram | Checkpoint row contention |
| `sinew.duplicates` | Counter | Tag `layer = consumer` |
| `sinew.quarantine.added` | Counter | Tag `reason` |

Each message gets a `process` span linked to the producer context from `traceparent`; validation failures are logged with the reason code and message ID, never the payload. Names are proposals to reconcile with the [metrics reference](/reference/metrics).

## Testing

- **Unit:** offset tracker (`complete`, compaction, stripes), scheduler fairness, eviction, validation steps per reason code.
- **Property-based:** for any interleaving of completions, the persisted checkpoint never covers an uncommitted offset and never loses a committed one; per-key handler order equals receive order under random failures and parking.
- **Conformance kit:** duplicates, kill after commit, lease renewal, lease loss, ordering under key-parallel consumption, rebalance drain, hostile ingress. Case IDs are in [testing strategy](/design/testing-strategy).
- **Deterministic simulation:** rebalances during retries, late commits from former owners, restarts with parked keys.

## Open questions

- Default poison policy for ordered routes (architecture section 19): `ParkKey` is the current default.
- Whether Service Bus sessions should park keys in session state instead of the parked table when the session ID equals the ordering key.
- Whether `Duration` should become the default fairness cost model once handler-duration EWMAs are proven stable.
