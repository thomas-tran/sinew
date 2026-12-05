# Scale tiers

A scale tier is a named set of defaults for the durable path: which relay mode, which duplicate-handling strategy, how many outbox shards, whether admission control adapts, how much tracing to sample. You pick one per service with `ScaleTier`, and feature code does not change between tiers. Start at T1 and move up when the numbers on this page say so.

## Quick start

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "ScaleTier": "T3"
  }
}
```

or in code:

```csharp
builder.Services.AddSinew(o => o.ScaleTier = ScaleTier.T3);
```

Any setting you configure explicitly wins over the tier's default. At startup the host logs the effective configuration and warns when a tier default cannot apply (for example offset checkpoints on a transport that is not an ordered log).

## What the numbers mean

"Billions of transactions" is a per-day figure that hides the rate you actually have to plan for. Convert it first:

| Load | Average | Peak (×5) | What it takes |
|---|---|---|---|
| 1 billion per day | ~11,600/s | ~58,000/s | T2–T3 configuration across a few dozen instances; data tier partitioned |
| 10 billion per day | ~116,000/s | ~580,000/s | T3–T4: CDC relay, offset checkpoints, sharded databases, cells |
| 1 billion per hour | ~278,000/s | ~1.4 million/s | T4: cells in several regions, Kafka-native streams for high-volume events |

No library makes a system handle these rates on its own. Partitioned data and stateless scale-out do. The framework's job is to add near-zero cost per message, scale linearly with partitions and instances, never introduce a central chokepoint (no shared broker connection, global lock or single relay), and degrade gracefully under overload. Because the outbox lives in each service's own database shard, outbox throughput grows with your data tier instead of capping it.

## The tiers

| Tier | Per service | E-commerce example | What it turns on |
|---|---|---|---|
| T1 | ≤ 1k msg/s | Back-office, B2B portal | Signal + sweeper relay, inbox table, JSON |
| T2 | 1k–20k msg/s | Mid-size store, normal days | Partitioned outbox, sharded relays, batch consumers, Protobuf for hot routes |
| T3 | 20k–200k msg/s | Large retailer at peak | CDC relay, offset-checkpoint dedupe, key-parallel consumers, adaptive admission, hot-SKU bucketing, sampled tracing, databases sharded by cell |
| T4 | 200k+ msg/s, multi-region | Marketplace peak day, clickstream | Cells per region, Kafka-native streams for high-volume events (best effort or idempotent aggregation), compact envelope, claim check |

Tier boundaries are planning estimates. The benchmark plan validates them; see [targets](#targets).

## Defaults by tier

| Setting | T1 | T2 | T3 | T4 |
|---|---|---|---|---|
| `Relay:Mode` | `Signal` | `Signal` | `Cdc` (see note) | `Cdc` |
| `Relay:Shards` | 1 | 16 | 16 | 16 |
| `Dedupe:Default` | `Inbox` | `Inbox` | `OffsetCheckpoint` on ordered-log consumer-group routes, `Inbox` elsewhere | same as T3 |
| Key-parallel consumers | Off | Off | On | On |
| `Admission:AdaptiveConcurrency:Enabled` | `false` | `false` | `true` | `true` |
| `Telemetry:SampleRatio` | 1.0 | 1.0 | 0.1 | 0.01 |
| Envelope | CloudEvents JSON | CloudEvents JSON | CloudEvents JSON | Compact binary on telemetry routes |
| Cells | Off | Off | Optional | On |

Note on SQL Server at T3: SQL Server CDC adds 5–20 s of latency. A SQL Server store stays on partitioned signal relays at T3 unless you set `Relay:Mode` to `Cdc` explicitly. See [CDC relay](/guide/hyperscale/cdc-relay).

Codecs are not chosen by tier. Switch hot routes to Protobuf or MessagePack per message when payload size or serialization cost shows up in profiles; see [messages](/guide/messages).

## How each tier scales

### T1: defaults

One relay per database, signalled after each commit, with a sweeper that recovers rows if the signal is lost. Consumers write an inbox row per message. This is the simplest configuration to operate and covers most back-office services.

### T2: partition the outbox

Outbox rows are sharded by a hash of the ordering key. Each shard has one lease, so relay workers scale across instances while per-key order holds. Relays claim in batches (`FOR UPDATE SKIP LOCKED` on PostgreSQL, `UPDLOCK, READPAST, ROWLOCK` on SQL Server) and send in batches (`ServiceBusMessageBatch`, Kafka linger and compression, RabbitMQ batched publisher confirms). Batch handlers commit one transaction per batch with a bulk dedupe write.

### T3: stop writing twice

At T3 the extra writes are the bottleneck: claim and mark-sent updates on the hot database, and one inbox row per consumed message. T3 removes both:

- The CDC relay reads committed inserts from the change log, so the outbox costs one insert per message and is cleaned up by dropping partitions.
- Offset checkpoints replace inbox rows on Kafka and Event Hubs consumer groups: one row per partition per transaction.
- Key-parallel consumers process different keys inside one partition concurrently and commit offsets up to the lowest unfinished message.
- Admission control protects the service from overload; see [admission](/guide/hyperscale/admission).

Hot keys need data-model changes no framework can make for you: Inventory keeps a hot SKU's stock in N bucket rows, and the `sinew.ordering.key_skew` metric tells you which keys need it.

### T4: contain the blast radius

At T4 one region or one database cluster is a failure domain you cannot afford. Cells give each slice of customers a full copy of the stack, and high-volume, loss-tolerant streams (clickstream, telemetry) go Kafka-native with best-effort delivery or idempotent aggregation. See [cells and regions](/guide/hyperscale/cells-and-regions).

## Moving up a tier

Change one thing at a time and watch the metrics in between.

| Move | Steps | Watch |
|---|---|---|
| T1 → T2 | Set `ScaleTier: T2`; the store migration adds the shard column (`dotnet sinew store migrate`); deploy. Existing rows drain on shard 0 | `sinew.outbox.oldest_age`, relay batch size |
| T2 → T3 relay | Enable the database's change capture; deploy with `Relay:Mode: Cdc`. The CDC relay drains rows left Ready by signal mode, then tails the log | `sinew.cdc.lag`, `sinew.cdc.retained` |
| T2 → T3 dedupe | Switch consumer-group routes to offset checkpoints one consumer at a time. The first run seeds the checkpoint from the broker's committed offsets; the inbox stays readable for the retention window | `sinew.duplicates` by layer |
| T3 → T4 | Introduce cells per [cells and regions](/guide/hyperscale/cells-and-regions) | Per-cell health and replication lag |

Moving down works in reverse. Keep the inbox for the dedupe retention window (7 days by default) after leaving offset checkpoints, so late redeliveries are still recognised.

## Targets

These are hypotheses to prove during implementation, not measured results.

| Track | Target |
|---|---|
| Local dispatch, warmed, internal route, no behaviors | ≤ 50 ns added mean versus a direct DI-resolved call; 0 B allocated |
| Local dispatch, three behaviors, synchronous completion | ≤ 120 ns added; 0 B allocated |
| T2: signal relay, one instance, batch 100 | ≥ 5,000 msg/s sustained; p99 producer commit to consumer commit ≤ 250 ms when healthy |
| T3: CDC relay | ≥ 50,000 msg/s per database shard |
| T3: Kafka consumer, offset checkpoint, batch 500 | ≥ 50,000 msg/s per instance for a simple handler |
| Overload | At 3× capacity, p99 of `Critical` routes stays within 2× of normal; `BestEffort` shed first |

Durable latency targets (p99, producer commit to consumer commit, healthy): ≤ 250 ms at T2; ≤ 1 s at T3 with CDC on PostgreSQL or Cosmos DB.

## Limits

- Throughput per service is bounded by your database shards and broker partitions, not by the tier setting. A tier without the matching data partitioning does not reach its range.
- Ordering caps one key at one message per handler duration at every tier.
- Offset checkpoints work only on ordered logs with one consumer per partition (Kafka consumer groups, Event Hubs). Kafka share groups, Service Bus and RabbitMQ use the inbox at every tier.
- Database-per-tenant at large tenant counts stays on signal mode, because CDC needs one change stream per database.

## Testing

Tier settings do not change semantics, so functional tests run at any tier with the in-memory transport and store. Validate capacity with a load harness against real infrastructure; the framework's own scale suite (T3 throughput, overload at 3×, hot-key skew, region failover) is described in the [testing strategy](/design/testing-strategy).

## Related

- [Admission and load shedding](/guide/hyperscale/admission)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Cells and multi-region](/guide/hyperscale/cells-and-regions)
- [Durability: outbox and relay modes](/guide/durability/)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Flash-sale order path diagram](/diagrams/05-high-throughput-dataflow.html)
