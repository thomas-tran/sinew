---
title: Relay design
description: How the outbox relay claims, sends and marks rows, with leases, fencing and ordering, and which parts are built.
type: design
area: durability
verified: 5457b84
---

# Relay design

::: info Status
Built: the polling relay (one lease per shard, fencing tokens, claims in commit order, a per-shard backoff with jitter, a send time limit of half the lease) on the in-memory, PostgreSQL, EF Core (PostgreSQL and SQL Server) and Cosmos DB stores. Tested on .NET 10 and .NET 11. Verified against: the store conformance kit, PostgreSQL 17.6, SQL Server on LocalDB (2022; the outbox quarantine on 2025). Not verified: any real broker or real Azure service. Not built: CDC mode, the member heartbeat and fair-share rebalancing, wake-up by local signal or `NOTIFY`, eager send, the sweeper, resharding with epochs, partition-based cleanup, the circuit breaker, per-tenant fair scheduling, the `Sinew:Relay:*` configuration keys and the Kafka transport. Sections that describe them are marked "Not built" and are design intent only. See [outbox and relay](/guide/messaging/outbox-and-relay) for the built behaviour. Decision records: [ADR M2](/adr/M2-outbox-ordering), [ADR M18](/adr/M18-outbox-quarantine).
:::

The relay moves committed outbox rows from a service's own database to a transport. It is the only component that turns "committed in the database" into "accepted by the broker", so its correctness defines whether a durable message can be lost, duplicated or reordered on the way out.

## Responsibilities

Built:

- Read committed, due outbox rows and hand them to the destination's `ITransportSender` in batches.
- Guarantee that a committed message is eventually sent while the database and broker are reachable (no loss).
- Preserve per-key order on the way to the broker (see [Ordering guarantees](#ordering-guarantees)).
- Spread shards across instances with leases and fencing tokens.
- Back off a failing shard without stopping the other shards.

A scheduled message is an outbox row with a later due time, so the relay needs no promotion step (see [scheduling](/design/scheduling)). Deleting sent rows is the retention loop's job, in batches, and is off unless you set `RetentionOptions.SentOutbox`.

Not built: the **Cdc** mode (change-log tailing), fair sharing of shards between instances, partition-based cleanup and per-tenant scheduling.

## Non-goals

- Deduplication. The relay may send a message more than once. The consumer's dedupe record is the authority ([consumer host](/design/consumer-host)).
- Payload transformation. The payload is stored as bytes and sent unchanged; the consumer's payload-hash check depends on that.
- Cross-database ordering. Order is defined per database (per outbox), not across services.
- Implementing CDC engines (design only). The relay would consume native change feeds or Debezium, and would not parse WAL itself beyond the `pgoutput` protocol.

## Context

The relay sits between the message store and the transport SPI (see the [component architecture](/design/#component-map)). The diagram shows one relay cycle for one shard. Only the polling relay is built.

![Sequence of one relay cycle: the relay acquires a shard lease, claims due outbox rows, sends them to the transport, then marks them sent under the fencing token, or releases them when the send fails.](/diagrams/02b-relay-consume-sequence.svg)

<DiagramInteractive name="02b-relay-consume-sequence" />

**Reading the diagram.** Read it top to bottom. The relay talks to two things only: the message store, which holds the outbox rows and the leases, and the transport. Steps 1 to 4 are the success path. Step 5 is the failure path and replaces step 4. The one thing to take away: the relay sends before it marks, so a crash between step 3 and step 4 sends the row again with the same message ID, which is why delivery is at least once.

1. **Relay to message store.** Acquires or renews the lease of the shard and gets its fencing token. A shard whose lease another relay holds is skipped.
2. **Relay to message store.** Claims due rows of the shard in sequence order, which is commit order, under the lease's fencing token.
3. **Relay to Transport.** Sends the rows as one batch per destination, in claim order. The payload is the stored bytes, unchanged, with the original message ID.
4. **Relay to message store.** Marks the accepted rows sent, matched by their sequence and conditioned on the fencing token. If fewer rows are marked than asked, another relay took the lease: this relay drops its lease and stops the cycle for the shard.
5. **Relay to message store (on failure).** Releases the rows the broker did not accept, counts the attempt and stores a short failure description. The shard backs off with jitter before its next cycle.

| Step | Who | What is committed | What can fail |
|---|---|---|---|
| 1 | Relay, store | The lease | Lease held by another relay: the shard is skipped |
| 2 | Relay, store | The claim | Store outage: the cycle fails and retries after a backoff |
| 3 | Relay, transport | Nothing in Sinew | Broker refuses or times out: step 5 |
| 4 | Relay, store | Rows marked sent | Lease lost: the update marks fewer rows, and the rest stay for the new owner |
| 5 | Relay, store | Rows released, attempt counted | Store outage: the claim lapses after the lease time and the rows are claimed again |

The table layouts are defined in [message store schema](/design/message-store-schema).

## Data structures and contracts

### Outbox row

The columns the relay reads or writes (`outbox` in the [schema](/design/message-store-schema)):

| Column | Meaning |
|---|---|
| `message_id` | Text, assigned at staging, never regenerated. Unique only within a tenant |
| `tenant` | Empty string without tenancy. Leads the key `(tenant, message_id)` |
| `shard` | `xxHash64` of the UTF-8 bytes of tenant, a newline and the key, modulo the shard count, where the key is the ordering key or, when there is none, the message ID. Fixed at staging |
| `sequence` | Assigned when the staging transaction commits; unique; orders rows within a shard |
| `destination`, `topic` | The logical destination and the resolved topic |
| `ordering_key` | Nullable |
| `due_at` | The row is claimable from this time. A scheduled message has a later value |
| `status` | 0 ready, 1 sent |
| `claim_owner`, `claim_fence`, `claim_until` | Who claimed the row, under which fence, and until when |
| `attempts`, `last_error` | Failed sends of this row and a short description of the last failure |
| `sent_at` | When the relay marked the row sent |
| `envelope`, `payload`, `payload_hash` | Header bytes, payload bytes as staged, and the payload hash |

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

Lease resources: the relay takes `relay:{shard}` for each shard it sends. The leases live in the database of the store, so one name per shard is enough. Not built: `relay-cdc:{database}` for a change-stream reader and `member:{instance}` heartbeats for fair shares.

Invariant: `FencingToken` is strictly increasing per resource across all acquisitions. A renewal keeps the token; a new acquisition after expiry gets a larger one.

The lease table lives in the same database as the outbox. That lets the fencing check run inside the same statement that changes outbox rows.

### Sender contract

The relay calls `ITransportSender.SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, ct)` (see [transport SPI](/design/transport-spi)). Outcome rules:

- Normal return: every envelope in the batch was accepted.
- `SendBatchException` with `FailedIndexes`: the listed envelopes were not accepted; the rest were.
- Any other exception: outcome unknown for every envelope; all are treated as not accepted and will be resent (possible duplicates).

The sender must also keep the **prefix property**: once an envelope of a batch is not accepted, no later envelope of that batch is accepted, and `FailedIndexes` lists every index from the first failure to the end. The relay treats the rows before the lowest failed index as accepted and releases the rest. If the indexes do not form a suffix, it logs event 104 and still resends from the first failed index. The Service Bus and Storage Queues senders send in order and report every index from the first failure on.

## Algorithms

### Signal mode: shard ownership

Built. There is no coordination between relays beyond the leases. Each cycle, a relay visits shards `0` to `Shards - 1` in order. For each shard it renews the lease it holds, or calls `TryAcquireAsync("relay:{shard}", instance, LeaseTtl)` when it holds none. A shard whose lease another relay holds is skipped. A relay that stops releases its leases.

With several instances, the shards therefore end up with whichever instance asked first, and an instance that starts late may hold none (`sinew.relay.leases.held` is 0 on a standby). A lease expires `LeaseTtl` after the last renewal, and then another instance takes the shard with a larger fencing token.

#### Not built: fair-share ownership

1. Each instance writes a `member:{instance}` heartbeat lease (TTL `Relay:LeaseTtl`, renewed every `Relay:LeaseRenewInterval`).
2. Every `Relay:RebalanceInterval`, an instance computes its fair share `ceil(shard_count / live_members)`.
3. If it holds fewer shards than its share, it calls `TryAcquireAsync("relay:{db}:{s}", ...)` on unowned shards in a random order.
4. If it holds more than `share + 1`, it drains one shard (finishes the in-flight batch, stops claiming) and releases its lease.
5. Each held shard runs one **shard worker** loop. Work never moves between shards without a lease change.

### Signal mode: shard cycle

Built. One pass over one shard, as `OutboxRelay.RunOnceAsync` runs it:

```text
if the shard is backing off: skip
lease = renew the held lease, or acquire; if none: skip
rows  = CLAIM(shard, fence = lease.FencingToken, limit = BatchSize, claim time = LeaseTtl)
if rows is empty: done
group rows by destination, in claim order
  (a row that cannot be prepared blocks this shard: release all rows, back off, other shards continue)
  (UnreadableRows = Quarantine: first park each damaged row, then renew the lease and go on with the other rows)
for each group:
    from the second group on: renew the lease; if it is gone, stop
    send the group with a time limit of LeaseTtl / 2
    accepted = all rows                       on normal return
             = rows before the lowest failed index   on SendBatchException
             = none                           on a timeout or any other exception
    MARK_SENT(accepted rows, fence)           -- 0 or fewer rows than asked: lease lost, stop the shard
    RELEASE(the other rows, fence)            -- claim_until = now, attempts + 1, last_error set
if any group failed: back off the shard
```

Cancellation (shutdown) releases every row not yet marked, then releases the lease.

`CLAIM` on PostgreSQL, as the store runs it:

```sql
WITH due AS (
    SELECT tenant, message_id FROM outbox
    WHERE status = 0 AND shard = @shard AND due_at <= @now
      AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until <= @now)
    ORDER BY sequence NULLS LAST
    LIMIT @batch
    FOR UPDATE SKIP LOCKED)
UPDATE outbox o
SET claim_owner = @owner, claim_fence = @fence, claim_until = @until
FROM due
WHERE o.tenant = due.tenant AND o.message_id = due.message_id
RETURNING o.message_id, o.tenant, o.message_type, o.contract_version, o.destination, o.topic, o.ordering_key,
          o.shard, o.envelope, o.payload, o.payload_hash, o.due_at, o.sequence, o.attempts
```

The store sorts the returned rows by `sequence`, because `UPDATE ... RETURNING` promises no order.

SQL Server uses the same shape with `WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(outbox_ready))` and `OUTPUT inserted.*`, inside a short transaction that first takes the ordering application lock in shared mode (see [commit-order sequence](/design/message-store-schema#commit-order-sequence)). The index hint keeps every claim on one plan: a claim that scanned the table and sorted would keep locks on rows it read but did not take, and `READPAST` would let a concurrent claim skip them.

The condition `claim_fence < @fence` is the important part. Rows claimed by a previous owner of the shard (a crashed or paused worker) are claimable by the new owner immediately, even if their `claim_until` has not passed. Without it, the new owner would skip those rows and send later rows for the same keys first.

A claimed row without a sequence is an error: the store throws and the cycle fails, because sending it would break ordering. It happens only if the sequence trigger (PostgreSQL) or the commit step (SQL Server) did not run. The claim runs in a transaction, so the throw undoes it and no row stays claimed until its claim expires. The two engines sort such a row differently: PostgreSQL last (`NULLS LAST`, the order of its index), SQL Server first. On SQL Server the claim fails as soon as the row is in the shard; on PostgreSQL the rows with a sequence ahead of it are still claimed and sent, and the claim fails once the batch reaches it.

`MARK_SENT` and `RELEASE` match rows by `sequence`, which is unique in the store, and by fence. A message ID is unique only within its tenant, so the store contract also has overloads that take message IDs, but the relay does not call them:

```sql
UPDATE outbox SET status = 1, claim_until = NULL, sent_at = @now
WHERE sequence = ANY(@sequences) AND claim_fence = @fence AND status = 0;

UPDATE outbox SET claim_until = @now, attempts = attempts + 1, last_error = @failure
WHERE sequence = ANY(@sequences) AND claim_fence = @fence AND status = 0;
```

If the update count of `MARK_SENT` is lower than the number of rows, a newer owner has adopted the rows. The relay counts `sinew.relay.lease.lost`, drops its lease and stops that shard's cycle without retrying. The newer owner resends those rows, and the consumer drops the duplicates. If a store reports more rows marked than it was given, the relay throws, because the store is not matching by sequence and fence.

### Signal mode: run loop

Built. `RunAsync` repeats the cycle over all shards. The wait after a cycle is `ActivePollInterval` (50 ms) when the cycle sent or released rows, `IdlePollInterval` (1 s) when it found nothing, and none when it sent at least `BatchSize` rows. A cycle that throws (a store outage) is logged as event 101 and retried after the backoff delay. On a graceful stop the loop finishes the cycle in progress, runs one last cycle, then releases its leases. When the host is disposed without a stop, as after a failed start, the cycle in progress is cancelled and there is no last cycle. An `ObjectDisposedException` in a cancelled cycle ends the loop and is not logged, because the relay, the store or the transport may be disposed under it.

#### Not built: wake-up paths

| Path | When | Latency |
|---|---|---|
| Local signal | The committing instance owns the row's shard. The unit of work signals the shard worker after commit | Sub-millisecond |
| PostgreSQL `NOTIFY` | The unit of work issues `NOTIFY sinew_relay, '<shard>'` inside the transaction; PostgreSQL delivers it only on commit. Shard owners `LISTEN` | About 1 ms after commit |
| Eager send (unkeyed rows) | The committing instance claims its own unkeyed rows by `message_id` right after commit and sends them | Sub-millisecond |

Eager send would apply only to rows with no ordering key: those have no order to protect, so the writer could send them without the shard lease. It would claim with a writer fence (`claim_fence = 0`, `claim_owner = instance`) and a short TTL; any shard owner could adopt them after the TTL. These latencies are design estimates and were not measured.

#### Not built: sweeper

A per-instance timer (`Relay:SweepInterval`, default 1 s) would cover what signals miss:

1. For each owned shard: run the worker loop once even without a signal (missed `NOTIFY`, crashed eager sender).
2. Acquire leases for orphaned shards (no live lease) up to the fair share.
3. Every `Relay:CleanupInterval`: detach or drop outbox partitions whose rows are all `sent` and older than `Relay:SentRetention`. Rows that are still `ready` keep a partition attached.

Built instead: the polling loop above visits every shard each cycle, and the retention loop deletes old sent rows in batches when `RetentionOptions.SentOutbox` is set.

### Damaged rows

Built, and off by default ([ADR M18](/adr/M18-outbox-quarantine)). With `UnreadableRowPolicy.Quarantine`, a claim that cannot be prepared is checked row by row. A row is damaged when no build can read its envelope: it is not JSON of the stored form, a required attribute is missing or invalid, or its text is not valid UTF-8. An envelope that names a format, CloudEvents version or encryption scheme this build does not know is not damaged, and blocks the shard under either policy.

1. Each damaged row is moved with `IOutboxQuarantineStore.QuarantineOutboxAsync`: one transaction that deletes the row, matched by sequence, fence and unsent status as in `MARK_SENT`, and inserts the quarantine record.
2. The relay renews the lease, because the moves took time, and stops if it is gone.
3. The other rows are prepared again and sent. If one of them still cannot be prepared, the shard is blocked as usual.

The record uses the `quarantine` table with the consumer name `sinew.outbox-relay` and the reason `UnreadableOutboxRow`. Its `envelope` column holds a versioned JSON object with the outbox columns and the damaged envelope in Base64; its `payload` column holds the payload. If an active record already holds the message ID, the new record has none, because the unique index allows one and refusing the move would block the shard.

A release (`QuarantineService.ReplayAsync`) checks that the envelope is readable and names the row's own message ID and tenant, then resolves the record and stages the row in one transaction. The row keeps its shard, unless the shard count is now lower; then the shard is computed again.

### Sharding and resharding

Built: rows are sharded at staging (see [outbox row](#outbox-row)). All rows of one key land in one shard and one shard has one lease, so one relay sends a key's rows in `sequence` order. The shard count is a builder setting (`Shards`) that the stager and the relay must share. Changing it while rows are unsent can reorder a key, because a key may map to a different shard: drain the outbox first.

#### Not built: partitions and the epoch barrier

The outbox table is not partitioned. Changing the shard count would use an epoch barrier:

1. An operator raises `Relay:Shards`; the new count is stored with `shard_epoch = e + 1`.
2. Rows staged after the switch carry the new epoch and the new shard number.
3. Workers for epoch `e + 1` do not send a key's rows while any row of epoch `e` is still `ready` in the database. In practice, epoch `e + 1` workers start only after all epoch `e` shards report empty.
4. Epoch `e` leases are released and deleted.

The barrier costs a short pause (typically one drain interval). It is the price of never reordering a key during resharding.

### Not built: CDC mode

Nothing in this section exists in the code. It is the design record for a later stage, and the statements about PostgreSQL, SQL Server, Cosmos DB and DynamoDB behaviour were not verified.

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

Built: a per-shard backoff. When any send of a shard's cycle fails, the shard is skipped until a delay passes. The delay after the n-th consecutive failed cycle is `min(BackoffInitial * 2^(n-1), BackoffMax)` (default 500 ms and 30 s), spread by equal jitter: the result is a random value from half to all of that number. A cycle without a failure resets the count. A failed send releases its rows at once (`claim_until = now`), so they are not stranded for a claim time. Other shards keep flowing. A database failure fails the cycle, which is retried with the same backoff schedule (event 101). The `sinew.outbox.oldest_age` gauge rises while rows wait, which is the alert signal ([failure handling](/guide/durability/)).

#### Not built: the circuit breaker

The design adds a circuit per (transport, destination):

1. **Closed.** Normal sending.
2. An unknown-outcome failure, or a failure ratio above 50% over the last 20 sends, opens the circuit. Claimed rows are released immediately (`claim_until = now`) so they are not stranded for a claim TTL.
3. **Open.** Workers for that destination stop claiming. Rows stay `ready`; the shard lease is kept, so ownership does not churn. Wait time grows exponentially from `Relay:Backoff:Initial` (100 ms) to `Relay:Backoff:Max` (30 s) with full jitter.
4. **Half-open.** One worker sends one small batch. Success closes the circuit; failure reopens it with the next delay.

### Not built: multi-tenant relay scheduling

Tenancy is a column on every key; there is no database per tenant, no tenant catalog and no per-tenant scheduling. The design for database-per-tenant:

With database-per-tenant, one instance can own shards in hundreds of databases. The relay uses a two-level scheduler:

1. Each tenant database is a **source** with a state: `hot` (signal or send in the last 10 s), `warm`, `idle`, or `failing`.
2. Poll intervals per state: hot uses `ActivePollInterval`; idle grows to `Relay:Tenancy:IdlePollMax` (30 s); failing grows to `Relay:Tenancy:FailingBackoffMax` (5 min).
3. A per-instance budget `Relay:Tenancy:MaxConcurrentSources` (default 32) caps how many databases are polled or sent concurrently, which also caps relay connections.
4. Sources are served by deficit round robin weighted by the tenant's catalog weight, so a large brand gets more send slots but cannot starve small sellers.
5. A tenant in `Moving` or `Suspended` status is skipped ([multi-tenancy](/design/multi-tenancy)).

CDC needs one change stream per database (one replication slot each on PostgreSQL), so database-per-tenant at large tenant counts uses signal mode.

## Ordering guarantees

Statement: for two messages M1 and M2 with the same ordering key and the same destination, staged in the same database, if M1's `sequence` is lower than M2's, the first delivery of M1 to the consumer precedes the first delivery of M2. The relay sends a claim one destination at a time, so rows of one key that go to different destinations are not ordered against each other.

What makes this hold:

1. All rows of a key share a shard, and a shard has one live lease. (The design for CDC would stream in commit order and choose lanes by key; it is not built.)
2. A relay sends a key's rows as a gap-free ascending run starting at the lowest unsent row. After the first failed row of a destination's batch it accepts nothing more of that batch (prefix property) and never skips a row.
3. A new owner adopts every row with an older fence, so it also starts at the lowest unsent row.
4. A stale worker that keeps sending after losing its lease can only send a run that the new owner also sends, starting from the same point. Two ascending runs from the same start, merged in any interleaving, still deliver the first copy of each message in order. The later copies are duplicates that the consumer drops. The window is short: the relay renews its lease before each destination's batch and stops when the renewal fails, and it cancels a send that takes longer than half the lease, releasing its rows, so it marks or releases rows while it still holds the lease.

What it does not cover:

- Two concurrent transactions that stage messages for the same key without touching a common row are ordered by commit order: the stores assign `sequence` at commit (ADR [M2](/adr/M2-outbox-ordering)), so a transaction that staged first but committed second gets the higher `sequence`. Which transaction commits first is not defined, so without a business row that serializes them the application cannot predict the order, but the relay never delivers the two in an order different from `sequence`. The PostgreSQL store pays for this with one commit-time lock (staging transactions commit one at a time). The SQL Server store takes an application lock in exclusive mode at commit and in shared mode for each claim. Other stores must meet the same invariant, and conformance case CK-S19 checks it.
- A scheduled message. The relay claims only rows whose due time has passed, so a message with a later due time is sent after a later-staged message for the same key that is already due ([scheduling](/design/scheduling#promotion)).
- Handlers declared `HandlerIsIdempotent` can see a late duplicate of an earlier message after a later one; they must write with a version check.
- Order across a regional failover is not guaranteed for keys in flight ([cells and regions](/guide/hyperscale/cells-and-regions)).
- Rows of one key sent to different destinations: each destination gets them in order, but the relay may send a later row to one destination before an earlier row to another.
- A damaged row, when `RelayOptions.UnreadableRows` is `Quarantine`. The relay parks the row and sends the later rows of its key without it; a released row gets a new `sequence`, so it is sent after them. Points 2 and 3 above then hold for the rows that are left. See [damaged rows](#damaged-rows).
- A sender that breaks the prefix property (see [sender contract](#sender-contract)). The relay cannot undo a later envelope the broker accepted; it resends from the first failed index and logs event 104.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Relay crashes after send, before mark | Shard lease expires | New owner adopts rows with an older fence and resends with the same `message_id` | No loss; duplicates dropped by the consumer |
| Relay paused (GC, VM freeze) past the lease time | `MARK_SENT` updates fewer rows than asked | The relay counts the loss and stops the shard; the new owner resends | Fenced writes; first-delivery order holds |
| A broker send hangs | The send passes half the lease time | The relay cancels it, releases the rows (outcome unknown, so they are resent) and backs off the shard | The relay does not mark or release rows after its lease lapsed because of a slow send |
| Lease lost between two destinations of one claim | Renewal before the next destination's batch fails | The relay stops the claim; the new owner adopts the remaining rows | Fenced writes |
| Two instances believe they own a shard | Fencing token comparison | Only the higher token can mark rows or claim adopted rows | One effective owner per shard |
| Broker unavailable | Send exceptions | Per-shard exponential backoff; rows are released | Rows stay `ready`; nothing lost |
| Partial batch failure | `SendBatchException.FailedIndexes` | Rows before the lowest failed index are marked; the rest are released | Prefix property per batch |
| A row whose envelope cannot be read | Exception while preparing the claim | The shard is blocked and backs off (event 102, `sinew.relay.shard.failures`); other shards continue | Order of the blocked shard is kept; an operator repairs or removes the row |
| A damaged row, `UnreadableRows` is `Quarantine` | `EnvelopeFormat.IsDamaged` after a failed preparation | The row is parked and the shard goes on (event 106, `sinew.relay.rows.quarantined`) | The row is in the outbox or the quarantine, never both; order of its key is given up |
| The store fails while a row is parked | The move throws | The shard is blocked and backs off (event 107); the rows are released | Nothing is parked on a failure that says nothing about the row |
| The lease is lost while rows are parked | The move matches no row, or the renewal after the last move fails | The relay stops the shard and sends nothing | Fenced writes |
| Store outage | The cycle throws | The run loop backs off and retries (event 101) | Committed rows survive |
| Store outage after the claim (mark or release throws) | The cycle throws | The shard waits one lease time, so the stranded claims lapse, then the next claim starts at the lowest unsent row | A later row of a key is never sent ahead of a stranded earlier one |
| Shutdown during a send | Cancellation | Unmarked rows are released and the lease is released, each within 5 seconds; a release that fails or times out is logged (event 105) and the claim and lease lapse on their own | No wait for the claim time; stopping does not throw |

Not built: failures that belong to CDC mode (replication slot loss, slot WAL retention, DynamoDB stream expiry), the circuit breaker, a missed `NOTIFY`, resharding while traffic flows and per-tenant database failure. The design rows were:

| Failure | Recovery in the design |
|---|---|
| Broker unavailable, circuit opens | Exponential back-off, half-open probe |
| PostgreSQL slot lost on failover (before 17) | Recreate the slot, table catch-up from the last checkpointed `sequence`, then stream |
| Slot WAL retention exceeds the limit | Table catch-up |
| DynamoDB stream older than 24 hours | Sparse-index sweeper |
| Missed `NOTIFY` or local signal | Adaptive poll and sweeper |
| Resharding while traffic flows | Epoch barrier |
| Tenant database failing | That source backs off to 5 minutes; others continue |

## Performance considerations

Built:

- Writes per message on the source database: insert, claim, mark and, with retention on, delete. Claim and mark are batched, so their cost is shared over `BatchSize`.
- The claim query seeks the partial index `outbox_ready (shard, sequence) WHERE status = 0`. On SQL Server the claim names the index, so the plan cannot change to a scan.
- Per shard, batches are sent one at a time, one destination after the other. Parallelism across shards comes from running several relay instances, because one instance visits shards in turn.
- The Service Bus and Storage Queues senders send a batch in order and report every index from the first failure.
- No throughput number is recorded for the relay in the benchmarks pages, so none is stated here.

Not built: payload buffers pooled across the claim and the sender, pipelined batches for adapters that preserve order across in-flight batches, CDC lanes, and the throughput targets of the earlier design (5,000 and 50,000 messages a second), which were hypotheses and were never measured.

## Configuration

Built: `RelayOptions`, set with `SinewMessagingBuilder.ConfigureRelay`. The shard count is a builder setting (`Shards`), because the stager and the relay must use one value. No relay setting is read from configuration keys.

| Option | Default | Notes |
|---|---|---|
| `Instance` | `relay-` and a random value | Name unique to the process; recorded as the claim owner |
| `Shards` | 1 | Must equal the stager's count; set on the builder |
| `BatchSize` | 100 | Rows claimed per shard and cycle |
| `LeaseTtl` | 30 s | Shard lease and row claim time. A send gets half of it |
| `UnreadableRows` | `Block` | `Quarantine` parks a damaged row; see [damaged rows](#damaged-rows) |
| `BackoffInitial` | 500 ms | Delay after the first failed send of a shard |
| `BackoffMax` | 30 s | Longest delay |
| `Jitter` | random | Returns 0 to 1; tests set a constant |
| `ActivePollInterval` | 50 ms | Wait after a cycle that sent or released rows |
| `IdlePollInterval` | 1 s | Wait after a cycle that found nothing |
| `WireProfiles` | CloudEvents for every route | Must match the stager |

Related, in other options: `MessagingHostOptions.RunRelay` (default `true`), `ShutdownTimeout` (25 s) and `BacklogSampleInterval` (15 s), and `RetentionOptions.SentOutbox` (default: keep every sent row).

Not built: the `Sinew:Relay:*` configuration keys of the earlier design: `Mode`, `LeaseRenewInterval`, `SafetyMargin`, `ClaimTtl`, `SweepInterval`, `RebalanceInterval`, `SentRetention`, `Backoff:Initial` and `Backoff:Max` (the 100 ms start and full jitter differ from the built 500 ms and equal jitter), `CdcSendLanes`, `CdcCheckpointInterval`, `Cosmos:FeedPollDelay` and `Tenancy:*`. The full built list lives in the [configuration reference](/reference/configuration).

## Observability

Built metrics (meter `Sinew`):

| Metric | Type | Meaning |
|---|---|---|
| `sinew.outbox.backlog` | Observable gauge | Due, unsent rows as of the last sample. Every sampling instance reports the same number |
| `sinew.outbox.oldest_age` | Observable gauge | Seconds the oldest due, unsent row has waited past its due time; the primary alert |
| `sinew.relay.sent` | Counter | Messages the broker accepted; tag `sinew.shard` |
| `sinew.relay.send.duration` | Histogram (s) | Time the broker took to accept a batch |
| `sinew.relay.batch.size` | Histogram | Messages in a batch |
| `sinew.relay.latency` | Histogram (s) | Envelope time (set at staging) to broker accept |
| `sinew.relay.resent` | Counter | Rows sent after an earlier failed attempt |
| `sinew.relay.lease.lost` | Counter | Lease lost or fenced; tag `sinew.shard` |
| `sinew.relay.shard.failures` | Counter | Attempts that found a row the relay could not prepare |
| `sinew.relay.rows.quarantined` | Counter | Damaged rows moved to the quarantine; tag `sinew.shard` |
| `sinew.relay.leases.held` | Observable gauge | Shard leases this relay holds |
| `sinew.relay.shards.backing_off` | Observable gauge | Shards skipped until a backoff passes |
| `sinew.relay.shards.failing` | Observable gauge | Shards blocked by an unreadable row |
| `sinew.relay.cycle.age` | Observable gauge | Seconds since the last completed cycle |

Traces: one `send {destination}` span per batch, with a link to each message's producer span (from the stored `traceparent`). Logs: event 100 (a send failed, rows released), 101 (a cycle failed), 102 (a shard is blocked by an unreadable row) 104 (a sender accepted a message after one it did not), 106 (a damaged row was parked; names the quarantine ID) and 107 (a row could not be parked). There is no log for a lease acquired or lost; the metric counts lost leases. The relay health check is `OutboxRelayHealthCheck`. The names and meanings are in the [metrics reference](/reference/metrics).

Not built: `sinew.relay.circuit.state`, `sinew.cdc.lag`, `sinew.cdc.retained` (the earlier design's `relay.cdc.slot_retained_bytes`), the `database`, `transport` and `tenant` tags, and logs for circuit transitions, epoch changes and slot recreation.

## Testing

Built, in `tests/Sinew.Messaging.Tests` (`OutboxRelayTests`, `FailureMatrix/RelayFailureTests`): sending the stored bytes, sending a row once, rolled-back and not-yet-due rows, a failing transport with backoff and resend under the same ID, a partial batch with per-key order, the prefix-property error log, a send that outlasts half the lease, lease renewal between destinations and loss to another relay, two tenants with one message ID, a crash after send with a later resend, two relays at once, a lease lost between send and mark, cancellation, an unreadable row that blocks only its own shard, and the backoff curve. `FailureMatrix/RelayQuarantineTests` and `Lifecycle/OutboxQuarantineReleaseTests` cover parking and releasing a damaged row: the default, the rows that must not be parked, a store failure and a crash before and after the move, a lost lease, and cancellation. The store conformance kit runs the claim, fencing and commit-order cases (CK-S19 among them) against the in-memory, PostgreSQL and EF Core stores. See [testing strategy](/design/testing-strategy) for the case IDs.

Not built: the seeded deterministic simulator, the scale suite (throughput targets, a 60 second broker outage, resharding under load) and CDC conformance cases.

## Open questions

- Should envelopes carry a per-key sequence number so consumers can detect, rather than only prevent, reordering (for example after a cross-region failover)?
- Embedded logical decoding versus Debezium for PostgreSQL and SQL Server CDC.
- Aurora DSQL: confirm the ordering semantics of its CDC stream before ordered routes are allowed on it. Until then, DSQL supports unordered routes only.
- Whether eager send of unkeyed rows should also be allowed in CDC mode to shave latency on SQL Server, where CDC adds 5 to 20 s.
