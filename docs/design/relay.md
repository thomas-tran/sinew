---
title: Relay design
description: How the outbox relay claims, sends and marks rows, with leases, fencing and ordering, and which parts are built.
type: design
area: durability
verified: af13b92
---

# Relay design

::: info Status
Built: the polling relay (shards, leases, fencing tokens, backoff with jitter, commit-order claims) on the in-memory, PostgreSQL and EF Core stores. Not built: Cdc mode, signal wake-up, circuit breaker and per-tenant fair scheduling; sections below that describe them are design intent only. Verified against: PostgreSQL 17.6 and the conformance kit. Not verified: a real broker. See [outbox and relay](/guide/messaging/outbox-and-relay) for the built behaviour. Decision records: [ADR M2](/adr/M2-outbox-ordering).
:::

The relay moves committed outbox rows from a service's own database to a transport. It is the only component that turns "committed in the database" into "accepted by the broker", so its correctness defines whether a durable message can be lost, duplicated or reordered on the way out.

## Responsibilities

- Read committed, due outbox rows and hand them to the route's `ITransportSender` in batches.
- Guarantee that a committed message is eventually sent while the database and broker are reachable (no loss).
- Preserve per-key order on the way to the broker (see [Ordering guarantees](#ordering-guarantees)).
- Spread work across instances with leases and fencing tokens, so no single relay is a chokepoint.
- Run in two modes: **Signal** (signal + sweeper, T1 to T2) and **Cdc** (change-log tailing, T3 to T4).
- Back off when a broker or database is unavailable, without stopping unrelated routes or tenants.
- Promote due scheduled messages into the send stream (owned with [scheduling](/design/scheduling)).
- Clean up sent rows by partition drop or TTL, never by large `DELETE` scans.

## Non-goals

- Deduplication. The relay may send a message more than once. The consumer's dedupe record is the authority ([consumer host](/design/consumer-host)).
- Payload transformation. The payload is stored as bytes and sent unchanged; the consumer's payload-hash check depends on that.
- Cross-database ordering. Order is defined per database (per outbox), not across services.
- Implementing CDC engines. The relay consumes native change feeds or Debezium; it does not parse WAL itself beyond the `pgoutput` protocol.

## Context

The relay sits between the message store and the transport SPI (see the [component architecture](/design/#component-map)). The diagram shows one relay cycle. Only the polling relay is built; the CDC path and the Kafka transport are not.

![Sequence of one relay cycle: the relay acquires a shard lease, claims due outbox rows, sends them to the transport, then marks them sent under the fencing token, or releases them when the send fails.](/diagrams/02b-relay-consume-sequence.svg)

<DiagramInteractive name="02b-relay-consume-sequence" />

**Reading the diagram.** Read it top to bottom. The relay talks to two things only: the message store, which holds the outbox rows and the leases, and the transport. Steps 1 to 4 are the success path. Step 5 is the failure path and replaces step 4. The one thing to take away: the relay sends before it marks, so a crash between step 3 and step 4 sends the row again with the same message ID, which is why delivery is at least once.

1. **Relay to message store.** Acquires or renews the lease of the shard and gets its fencing token.
2. **Relay to message store.** Claims due rows of the shard in sequence order, which is commit order.
3. **Relay to Transport.** Sends the rows as a batch per destination. The payload is the stored bytes, unchanged, with the original message ID.
4. **Relay to message store.** Marks the accepted rows sent, conditioned on the fencing token. If fewer rows are marked than asked, another relay took the lease and this one drops it.
5. **Relay to message store (on failure).** Releases the rows the broker did not accept, counts the attempt and stores a short failure description. The shard backs off with jitter before its next cycle.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Relay, store | The lease | Lease held by another relay: the shard is skipped |
| 2 | Relay, store | The claim | Store outage: the cycle fails and retries after a backoff |
| 3 | Relay, transport | Nothing in Sinew | Broker refuses or times out: step 5 |
| 4 | Relay, store | Rows marked sent | Lease lost: rows stay for the new owner |
| 5 | Relay, store | Rows released, attempt counted | Store outage: the claim lapses and the rows are claimed again |

The table layouts referred to below are defined in [message store schema](/design/message-store-schema); column names here are logical.

## Data structures and contracts

### Outbox row (logical)

| Column | Meaning |
|---|---|
| `message_id` | UUIDv7, assigned at staging, never regenerated |
| `tenant_id` | Leads every key in shared-tenancy databases |
| `shard` | `hash(ordering_key) mod shard_count`, or `hash(message_id)` when unkeyed; fixed at staging |
| `shard_epoch` | Shard-count epoch at staging time (used during resharding) |
| `seq` | Monotonic staging sequence within the database |
| `destination`, `topic` | Resolved route and topic (topics are resolved at staging) |
| `ordering_key` | Nullable |
| `status` | `ready`, `sent`, `quarantined` (scheduled rows live separately until due) |
| `claim_owner`, `claim_fence`, `claim_until` | Signal mode only |
| `attempts`, `last_error` | Send attempts (not handler attempts) |
| `envelope`, `payload` | Header bytes and payload bytes as staged |

### Lease store

The relay uses the store SPI's `ILeaseStore`:

```csharp
public interface ILeaseStore
{
    ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct);
    ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct);
    ValueTask ReleaseAsync(Lease lease, CancellationToken ct);
}

public sealed record Lease(string Resource, string Owner, long FencingToken, DateTimeOffset ExpiresAt);
```

Lease resources used by the relay:

| Resource | Holder | Mode |
|---|---|---|
| `relay:{database}:{shard}` | The worker that sends that shard | Signal |
| `relay-cdc:{database}` | The single reader of the database's change stream | Cdc |
| `member:{instance}` | Instance heartbeat, used to compute fair shares | Both |

Invariant: `FencingToken` is strictly increasing per resource across all acquisitions. A renewal keeps the token; a new acquisition after expiry gets a larger one.

The lease table lives in the same database as the outbox. That lets the fencing check run inside the same statement or transaction that changes outbox rows.

### Sender contract

The relay calls `ITransportSender.SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, ct)` (see [transport SPI](/design/transport-spi)). Outcome rules:

- Normal return: every envelope in the batch was accepted.
- `SendBatchException` with `FailedIndexes`: the listed envelopes were not accepted; the rest were.
- Any other exception: outcome unknown for every envelope; all are treated as not accepted and will be resent (possible duplicates).

For ordered routes the adapter must also guarantee the **prefix property**: if an envelope for key K is not accepted, no later envelope for K in the same batch is accepted. Kafka's idempotent producer gives this per partition; Service Bus achieves it by sending one session's messages in one atomic `ServiceBusMessageBatch`.

## Algorithms

### Signal mode: shard ownership

1. Each instance writes a `member:{instance}` heartbeat lease (TTL `Relay:LeaseTtl`, renewed every `Relay:LeaseRenewInterval`).
2. Every `Relay:RebalanceInterval`, an instance computes its fair share `ceil(shard_count / live_members)`.
3. If it holds fewer shards than its share, it calls `TryAcquireAsync("relay:{db}:{s}", ...)` on unowned shards in a random order.
4. If it holds more than `share + 1`, it drains one shard (finishes the in-flight batch, stops claiming) and releases its lease.
5. Each held shard runs one **shard worker** loop. Work never moves between shards without a lease change.

### Signal mode: shard worker

```text
loop:
  wait for: local signal | NOTIFY for this shard | poll timer | stop
  if lease.ExpiresAt - now < Relay:SafetyMargin: stop sending, try renew, continue
  rows = CLAIM(shard, fence = lease.FencingToken, limit = Relay:BatchSize)
  if rows is empty: back off poll timer (ActivePollInterval -> IdlePollInterval); continue
  batch = rows in seq order
  for each route group in batch (preserving seq order per key):
      try SendBatchAsync(group)
      on success: accepted = all
      on SendBatchException e: accepted = all except e.FailedIndexes; stopKeys = keys of failed
      on other exception: accepted = none; open transport circuit (see Back-off)
      drop from accepted any row of a key in stopKeys with seq > failed row's seq
  MARK_SENT(accepted, fence)          -- fenced; 0 rows updated means lease lost: stop the worker
  RELEASE(not accepted, fence)        -- claim_until = now, attempts += 1
```

`CLAIM` on PostgreSQL:

```sql
WITH next AS (
    SELECT message_id
    FROM outbox
    WHERE shard = @shard AND status = 'ready' AND due_at <= @now
      AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until < @now)
    ORDER BY seq
    LIMIT @batch
    FOR UPDATE SKIP LOCKED)
UPDATE outbox o
SET claim_owner = @owner, claim_fence = @fence, claim_until = @now + @claim_ttl
FROM next
WHERE o.message_id = next.message_id
RETURNING o.message_id, o.seq, o.destination, o.topic, o.ordering_key, o.envelope, o.payload;
```

SQL Server uses the same shape with `WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(outbox_ready))` and `OUTPUT inserted.*`. The index hint keeps every claim on one plan: a claim that scanned the table and sorted would keep locks on rows it read but did not take, and `READPAST` would let a concurrent claim skip them.

The condition `claim_fence < @fence` is the important part. Rows claimed by a previous owner of the shard (a crashed or paused worker) are claimable by the new owner immediately, even if their `claim_until` has not passed. Without it, the new owner would skip those rows and send later rows for the same keys first.

`MARK_SENT`:

```sql
UPDATE outbox SET status = 'sent', sent_at = @now
WHERE message_id = ANY(@ids) AND claim_fence = @fence;
```

If the update count is lower than `@ids.Length`, a newer owner has adopted the rows. The worker stops, logs `relay.lease_lost` and does not retry. The newer owner will resend those rows; the consumer drops the duplicates.

### Signal mode: wake-up paths

| Path | When | Latency |
|---|---|---|
| Local signal | The committing instance owns the row's shard. The unit of work signals the shard worker after commit | Sub-millisecond |
| PostgreSQL `NOTIFY` | The unit of work issues `NOTIFY sinew_relay, '<shard>'` inside the transaction; PostgreSQL delivers it only on commit. Shard owners `LISTEN` | ~1 ms after commit |
| Adaptive poll | All stores. `Relay:ActivePollInterval` (50 ms) while the shard sent anything in the last 10 s, growing to `Relay:IdlePollInterval` (1 s) | ≤ poll interval |
| Eager send (unkeyed rows) | The committing instance claims its own unkeyed rows by `message_id` right after commit and sends them | Sub-millisecond |

Eager send applies only to rows with no ordering key: those have no order to protect, so the writer can send them without the shard lease. It claims with a writer fence (`claim_fence = 0`, `claim_owner = instance`) and a short TTL; any shard owner may adopt them after the TTL. SQL Server has no `NOTIFY`, so keyed rows written on a non-owner instance rely on the adaptive poll; the 50 ms active interval keeps the T2 target (p99 ≤ 250 ms commit to consumer commit) reachable.

### Signal mode: sweeper

The sweeper is a per-instance timer (`Relay:SweepInterval`, default 1 s) that covers what signals miss:

1. For each owned shard: run the worker loop once even without a signal (missed `NOTIFY`, crashed eager sender).
2. Acquire leases for orphaned shards (no live lease) up to the fair share.
3. Promote due scheduled rows into the outbox ([scheduling](/design/scheduling)).
4. Every `Relay:CleanupInterval`: detach or drop outbox partitions whose rows are all `sent` and older than `Relay:SentRetention`. Rows that are still `ready` keep a partition attached.

### Partitioned outbox and resharding

Rows are sharded at staging by `hash(ordering_key) mod shard_count` using a stable hash (xxHash64 over the UTF-8 key with the tenant prefixed). All rows of one key land in one shard, one shard has one lease, so one worker sends a key's rows in `seq` order.

Changing `shard_count` uses an epoch barrier:

1. An operator raises `Relay:Shards`; the new count is stored with `shard_epoch = e + 1`.
2. Rows staged after the switch carry the new epoch and the new shard number.
3. Workers for epoch `e + 1` do not send a key's rows while any row of epoch `e` is still `ready` in the database. In practice, epoch `e + 1` workers start only after all epoch `e` shards report empty.
4. Epoch `e` leases are released and deleted.

The barrier costs a short pause (typically one drain interval). It is the price of never reordering a key during resharding.

### CDC mode

```text
reader (holds relay-cdc:{db} lease):
  position = load checkpoint
  stream = open change stream at position (inserts on outbox only)
  for each change in commit order:
      lane = hash(ordering_key or message_id) mod Relay:CdcSendLanes
      enqueue change on lane (bounded; blocks the reader when full)
  checkpointer (every Relay:CdcCheckpointInterval):
      safe = lowest position not yet acknowledged by every lane (contiguous watermark)
      confirm safe to the source; persist checkpoint
```

Each lane batches and sends like a shard worker, but needs no claim or mark: the checkpoint is the only write, so the hot database sees inserts only. The contiguous-watermark rule means a crash replays from the last safe position, which can resend messages that were already accepted (duplicates, never loss).

| Store | Change source | Ordering | Notes |
|---|---|---|---|
| PostgreSQL | Logical decoding with `pgoutput`; `CREATE PUBLICATION sinew_outbox FOR TABLE outbox WITH (publish = 'insert')` | Transactions arrive in commit order | Typically sub-second. One replication slot per database |
| SQL Server | SQL Server CDC on the outbox table; the relay reads `cdc.fn_cdc_get_all_changes_*` by LSN range | LSN order | The capture job polls the log every 5 s by default; Azure SQL Database runs capture on a fixed 20 s schedule with no SLA |
| Cosmos DB | Change feed processor (latest-version mode) with a lease container | Per logical partition key | Near real-time, but the processor waits 5 s by default when idle: set `Relay:Cosmos:FeedPollDelay` (default here 250 ms) |
| DynamoDB | DynamoDB Streams through a shard-lease reader | Per item within a stream shard | See caveats below |
| Aurora DSQL | DSQL change data capture to Kinesis | To be verified | DSQL has no `SKIP LOCKED`, so signal mode is not supported |

**PostgreSQL slot management.**
- The slot is created by `dotnet sinew store migrate` (or by the relay on first start in development) as a logical slot with `pgoutput`.
- On PostgreSQL 17 and later the slot is created with failover enabled, so it survives a primary failover on a synchronized standby. On earlier versions, a failover loses the slot: the relay recreates it and catches up by reading `ready`-equivalent rows from the outbox table by `seq` above the last checkpointed `seq` before switching to the stream.
- A slot retains WAL until its confirmed position advances. If the relay is down, WAL grows. The relay exports `relay.cdc.slot_retained_bytes`, and the recommended database setting is `max_slot_wal_keep_size` sized to cover the longest tolerated relay outage. If the slot is invalidated, the relay falls back to the table catch-up above.
- Only the lease holder streams from the slot; a second reader would be rejected by PostgreSQL anyway.

**DynamoDB caveats.**
- Stream records produced by one `TransactWriteItems` call are not atomic in the stream and may interleave with records from other transactions. The relay therefore treats each outbox item as independently publishable and never waits for "the rest of the transaction".
- Order is guaranteed only for the same item, within a shard lineage. To order a key, outbox items for a key share a partition key (`{tenant}#ob#{bucket}`, bucket = shard) with a UUIDv7 sort key, so they land in the same stream shard lineage in write order. Parent shards are drained before their children.
- Stream records are retained for 24 hours. A relay outage longer than that is covered by a sweeper that queries a sparse index of unsent outbox items.
- Kinesis Data Streams for DynamoDB does not guarantee item order and can emit duplicates, so it is not used for ordered routes.

**Cleanup in CDC mode.** Outbox rows are never updated. PostgreSQL and SQL Server partition the outbox by creation day and drop partitions once the checkpoint has passed them and `Relay:SentRetention` has elapsed. Cosmos DB and DynamoDB set a TTL attribute at staging.

### Back-off when the broker is down

Each (transport, destination) has a circuit:

1. **Closed.** Normal sending.
2. An unknown-outcome failure, or a failure ratio above 50% over the last 20 sends, opens the circuit. Claimed rows are released immediately (`claim_until = now`) so they are not stranded for a claim TTL.
3. **Open.** Workers for that destination stop claiming. Rows stay `ready`; the shard lease is kept, so ownership does not churn. Wait time grows exponentially from `Relay:Backoff:Initial` (100 ms) to `Relay:Backoff:Max` (30 s) with full jitter.
4. **Half-open.** One worker sends one small batch. Success closes the circuit; failure reopens it with the next delay.

Other destinations on other transports keep flowing. The oldest-outbox-age metric rises, which is the alert signal ([failure handling](/guide/durability/)).

A database failure is handled per database: the worker's claim fails, the worker backs off on the same schedule, and leases on other databases are unaffected.

### Multi-tenant relay scheduling

With database-per-tenant, one instance can own shards in hundreds of databases. The relay uses a two-level scheduler:

1. Each tenant database is a **source** with a state: `hot` (signal or send in the last 10 s), `warm`, `idle`, or `failing`.
2. Poll intervals per state: hot uses `ActivePollInterval`; idle grows to `Relay:Tenancy:IdlePollMax` (30 s); failing grows to `Relay:Tenancy:FailingBackoffMax` (5 min).
3. A per-instance budget `Relay:Tenancy:MaxConcurrentSources` (default 32) caps how many databases are polled or sent concurrently, which also caps relay connections.
4. Sources are served by deficit round robin weighted by the tenant's catalog weight, so a large brand gets more send slots but cannot starve small sellers.
5. A tenant in `Moving` or `Suspended` status is skipped ([multi-tenancy](/design/multi-tenancy)).

CDC needs one change stream per database (one replication slot each on PostgreSQL), so database-per-tenant at large tenant counts uses signal mode.

## Ordering guarantees

Statement: for two messages M1 and M2 with the same ordering key and the same destination, staged in the same database, if M1's `seq` is lower than M2's, the first delivery of M1 to the consumer precedes the first delivery of M2. The relay sends a claim one destination at a time, so rows of one key that go to different destinations are not ordered against each other.

What makes this hold:

1. All rows of a key share a shard, and a shard has one live lease. CDC streams in commit order and lanes are chosen by key.
2. A worker sends a key's rows as a gap-free ascending run starting at the lowest unsent row. It stops a key at the first failure (prefix property) and never skips a row.
3. A new owner adopts every row with an older fence, so it also starts at the lowest unsent row.
4. A stale worker that keeps sending after losing its lease can only send a run that the new owner also sends, starting from the same point. Two ascending runs from the same start, merged in any interleaving, still deliver the first copy of each message in order. The later copies are duplicates that the consumer drops. The window is short: the relay renews its lease before each destination's batch and stops when the renewal fails, and it cancels a send that takes longer than half the lease, releasing its rows, so it marks or releases rows while it still holds the lease.

What it does not cover:

- Two concurrent transactions that stage messages for the same key without touching a common row are ordered by commit order, in both CDC and signal mode: the stores assign `seq` at commit (ADR [M2](/adr/M2-outbox-ordering)), so a transaction that staged first but committed second gets the higher `seq`. Which transaction commits first is not defined, so without a business row that serializes them the application cannot predict the order, but the relay never delivers the two in an order different from `seq`. The PostgreSQL store pays for this with one commit-time lock (staging transactions commit one at a time); other stores must meet the same invariant, and conformance case CK-S19 checks it.
- Handlers declared `HandlerIsIdempotent` can see a late duplicate of an earlier message after a later one; they must write with a version check.
- Order across a regional failover is not guaranteed for keys in flight ([cells and regions](/guide/hyperscale/cells-and-regions)).
- Rows of one key sent to different destinations: each destination gets them in order, but the relay may send a later row to one destination before an earlier row to another.
- A sender that breaks the prefix property below. The relay cannot undo a later envelope the broker accepted; it resends from the first failed index and logs event 104.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Relay crashes after send, before mark | Shard lease expires | New owner adopts rows with older fence and resends with the same `message_id` | No loss; duplicates dropped by consumer |
| Worker paused (GC, VM freeze) past lease TTL | `MARK_SENT` updates fewer rows than sent | Worker stops; new owner resends | Fenced writes; first-delivery order holds |
| A broker send hangs | The send passes half the lease TTL | The relay cancels it, releases the rows (outcome unknown, so they are resent) and backs off | The relay never marks or releases rows after its lease lapsed because of a slow send |
| Lease lost between two destinations of one claim | Renewal before the next destination's batch fails | The worker stops the claim; the new owner adopts the remaining rows | Fenced writes |
| Two instances believe they own a shard | Fencing token comparison | Only the higher token can mark or claim adopted rows | One effective owner per shard |
| Broker unavailable | Send exceptions, circuit opens | Exponential back-off, half-open probe | Rows stay `ready`; nothing lost |
| Partial batch failure | `SendBatchException.FailedIndexes` | Accepted rows marked; failed key's later rows released | Prefix property per key |
| Database failover (signal mode) | Connection errors | Reconnect; leases expire and are reacquired with higher tokens | Committed rows survive (RPO 0 in region) |
| PostgreSQL slot lost on failover (pre-17) | Slot missing at reconnect | Recreate slot, table catch-up from last checkpointed `seq`, then stream | No loss; duplicates possible |
| Slot WAL retention exceeds limit | `relay.cdc.slot_retained_bytes` alert; slot invalidated | Table catch-up | No loss while outbox rows retained |
| DynamoDB stream older than 24 h | Iterator expired | Sparse-index sweeper | No loss |
| Missed `NOTIFY` or local signal | None needed | Adaptive poll and sweeper | Bounded extra latency |
| Resharding while traffic flows | Epoch mismatch | Epoch barrier | No per-key reordering |
| Tenant database failing | Claim errors on one source | That source backs off to 5 min; others continue | Isolation between tenants |

## Performance considerations

- Writes per message on the source database: Signal mode is insert + claim + mark + cleanup (claim and mark are batched, so per-message cost is amortized over `BatchSize`). CDC is insert only, with cleanup by partition drop.
- The claim query must be an index seek on `(shard, status, seq)` with a partial index on `status = 'ready'` where the store supports it.
- Payload bytes are read into pooled buffers and passed to the sender without copying or re-serializing.
- Per shard, batches are sent one at a time (no pipelining) unless the adapter declares that it preserves order across in-flight batches (Kafka with idempotence and `max.in.flight.requests.per.connection ≤ 5`). Parallelism comes from shards.
- Design targets: T2 signal relay, one instance, batch 100: ≥ 5,000 msg/s sustained. T3 CDC relay: ≥ 50,000 msg/s per database shard. These are hypotheses to validate (architecture section 8.8).
- Batch sends: `ServiceBusMessageBatch`, Kafka producer batching with linger and compression, RabbitMQ publisher confirms in batches.

## Configuration

| Key (`Sinew:Relay:*`) | Default | Notes |
|---|---|---|
| `Mode` | `Signal` (T1–T2), `Cdc` (T3–T4) | `Signal` or `Cdc` |
| `BatchSize` | 100 | Rows per claim or per lane batch |
| `Shards` | 1 (T1), 16 (T2), 64 (T3 signal) | Changing it triggers the epoch barrier |
| `LeaseTtl` | 30 s | Shard and CDC leases |
| `LeaseRenewInterval` | 10 s | |
| `SafetyMargin` | 5 s | Worker stops sending this long before lease expiry |
| `ClaimTtl` | 30 s | Claim lifetime for rows |
| `ActivePollInterval` | 50 ms | |
| `IdlePollInterval` | 1 s | |
| `SweepInterval` | 1 s | |
| `RebalanceInterval` | 15 s | |
| `SentRetention` | 3 days | Before partition drop or TTL |
| `Backoff:Initial` / `Backoff:Max` | 100 ms / 30 s | Full jitter |
| `CdcSendLanes` | 16 | |
| `CdcCheckpointInterval` | 1 s | |
| `Cosmos:FeedPollDelay` | 250 ms | Cosmos SDK default is 5 s |
| `Tenancy:MaxConcurrentSources` | 32 | Per instance |
| `Tenancy:IdlePollMax` | 30 s | |
| `Tenancy:FailingBackoffMax` | 5 min | |

The full list lives in [configuration reference](/reference/configuration).

## Observability

Metrics (tags: `database`, `shard`, `destination`, `transport`, bounded `tenant`):

| Metric | Type | Meaning |
|---|---|---|
| `sinew.outbox.backlog` | Gauge | Ready rows per shard |
| `sinew.outbox.oldest_age` | Gauge | Age of the oldest ready row; primary alert |
| `sinew.relay.sent` | Counter | Messages accepted by the broker |
| `sinew.relay.send.duration` | Histogram | Per batch |
| `sinew.relay.batch.size` | Histogram | |
| `sinew.relay.latency` | Histogram | Commit time to broker accept |
| `sinew.relay.lease.lost` | Counter | Fenced mark or failed renewal |
| `sinew.relay.circuit.state` | Gauge | 0 closed, 1 half-open, 2 open |
| `sinew.relay.resent` | Counter | Rows sent more than once |
| `sinew.cdc.lag` | Gauge | Source head position minus checkpoint, in seconds |
| `sinew.cdc.retained` | Gauge | PostgreSQL only |

Traces: one `send` span per batch with links to each message's producer span (from `traceparent`), following OpenTelemetry messaging conventions. Logs: lease acquired, released and lost; circuit transitions; epoch changes; slot recreation. Names are proposals to reconcile with the [metrics reference](/reference/metrics).

## Testing

- **Unit:** claim query generation per store; prefix-property enforcement on partial failures; epoch barrier logic; fair-share computation.
- **Conformance kit** (every store with a relay): outbox atomicity, claim exclusivity, kill-after-send, lease expiry and adoption, CDC commit order and checkpoint resume, retention cleanup that never drops `ready` rows. See [testing strategy](/design/testing-strategy) for the case IDs.
- **Deterministic simulation:** a seeded simulator runs several relay workers, a lease store and a fake broker, and injects pauses past the lease TTL, crashes between send and mark, partial batch failures and broker outages. Invariants checked after every step: no committed row is permanently unsent while the broker is reachable; the first delivery of each key is in `seq` order; no row is marked by a fence lower than the shard's current token.
- **Scale suite:** T2 and T3 throughput targets, broker outage of 60 s with recovery, resharding under load.

## Open questions

- Should envelopes carry a per-key sequence number so consumers can detect, rather than only prevent, reordering (for example after a cross-region failover)?
- Embedded logical decoding versus Debezium for PostgreSQL and SQL Server CDC (architecture section 19).
- Aurora DSQL: confirm the ordering semantics of its CDC stream before ordered routes are allowed on it. Until then, DSQL supports unordered routes only.
- Whether eager send of unkeyed rows should also be allowed in CDC mode to shave latency on SQL Server, where CDC adds 5 to 20 s.
