# Kafka

The Kafka adapter publishes and consumes Kafka topics in two modes: **consumer groups**, which give per-key order and suit integration events such as `OrderPlaced`, and **share groups** (Kafka 4.2+), which turn a topic into a work queue with per-record settlement but no order. It runs against self-managed Kafka, Amazon MSK, Confluent Cloud, the Azure Event Hubs Kafka endpoint and Google Managed Service for Apache Kafka. Use it for the high-volume event streams of the e-commerce platform: `orders`, `inventory` and `PriceChanged`.

## Quick start

```bash
dotnet add package Sinew.Transport.Kafka
```

```json
{
  "ConnectionStrings": {
    "Inventory": "Host=inventory-db;Database=inventory;Username=inventory-app",
    "Kafka": "broker-1:9092,broker-2:9092,broker-3:9092"
  },
  "Sinew": {
    "ServiceName": "inventory",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Inventory" },
    "Transports": {
      "events": { "Provider": "Kafka", "ConnectionStringName": "Kafka" }
    },
    "Routes": { "orders.*": "events", "inventory.*": "events" },
    "ScaleTier": "T3"
  }
}
```

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId, Guid CustomerId,
    IReadOnlyList<OrderLine> Lines, decimal Total) : IIntegrationEvent;

public sealed class ReserveStock(InventoryDb db, IDispatcher dispatcher) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        // conditional stock updates; see the durability guide
        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

Orders' relay produces `OrderPlaced` to topic `orders` with key `OrderId`. Inventory reads it in consumer group `inventory`, commits stock changes, `StockReserved` and the offset checkpoint in one transaction, and never reserves stock twice for a redelivered event.

## When to use it

| Good fit | Poor fit |
|---|---|
| Ordered event streams at T2–T4 | Low-volume commands that need per-message retries and a native DLQ (consumer groups) |
| Replay from retained history | Native delayed delivery (Kafka has none) |
| Many independent subscribers reading the same stream | Broker-side topic filtering (Kafka has none) |
| Work queues with more consumers than partitions (share groups) | Ordered work queues (share groups never order) |

## Consumer groups and share groups

Choose the mode per transport. To use both against one cluster, declare two transports with the same connection string:

```json
"Transports": {
  "events": { "Provider": "Kafka", "ConnectionStringName": "Kafka" },
  "work":   { "Provider": "Kafka", "ConnectionStringName": "Kafka", "ConsumerMode": "ShareGroup" }
},
"Routes": {
  "orders.*":              "events",
  "inventory.*":           "events",
  "catalog.resize-image":  "work"
}
```

| Aspect | Consumer group | Share group (KIP-932) |
|---|---|---|
| Kafka version | Any supported | 4.2+ (production-ready) |
| Settlement | Offset commit; the adapter commits a contiguous per-partition watermark | Per record: accept, release, reject, renew |
| Ordering | Per partition, so per key | None |
| Parallelism | Partitions, plus key-parallel processing inside each partition | More consumers than partitions |
| Delivery count | Not tracked by the broker | Tracked per record |
| Dead letter | None | DLQ topic from 4.4 |
| Long handlers | `max.poll.interval.ms` (5 min default); adapter pauses the partition | Record lock (30 s default), renewed by the adapter |
| Dedupe strategies | Inbox, offset checkpoint, idempotent handler | Inbox or idempotent handler; offset checkpoint is rejected at startup |
| Typical routes | `OrderPlaced`, `StockChanged`, `PriceChanged` | Unordered background work: image resizing, email rendering, report generation |
| Managed availability | Everywhere | MSK 4.2 Standard brokers; not MSK Express, not Google Managed Kafka (3.7.1) |

Share-group routes use the inbox strategy because offset checkpoints need one consumer per partition that owns a contiguous range of offsets. Startup rejects an ordered route on a share-group transport.

## Authentication

| Platform | Mechanism | Configuration |
|---|---|---|
| Amazon MSK | IAM (SASL/OAUTHBEARER with AWS signing); works for .NET clients | `"Sasl": { "Mechanism": "OAuthBearer", "TokenProvider": "AwsMskIam" }`; credentials from EKS Pod Identity, IRSA or the ECS task role |
| Azure Event Hubs Kafka endpoint | Microsoft Entra ID (SASL/OAUTHBEARER) | `"TokenProvider": "AzureEntra"`; managed identity through `DefaultAzureCredential` |
| Google Managed Kafka | SASL/OAUTHBEARER, SASL/PLAIN or mTLS | `"TokenProvider": "GoogleCloud"` for OAUTHBEARER with Workload Identity Federation |
| Confluent Cloud | SASL/PLAIN with an API key, or OAuth | API key and secret from Key Vault, Secrets Manager or Secret Manager through `ConnectionStrings`, never in the `Sinew` section |
| Self-managed | SASL/SCRAM, mTLS or OAuth | `Client` pass-through settings |
| Local container | None | Plain `localhost:9092` |

Producers and consumers authenticate as their workload identity. Restrict each service with topic ACLs: Orders may write `orders`, Inventory may read `orders` and write `inventory`. This blocks a forged producer on a shared topic.

```json
"events": {
  "Provider": "Kafka",
  "ConnectionStringName": "Kafka",
  "Sasl": { "Mechanism": "OAuthBearer", "TokenProvider": "AwsMskIam" },
  "Client": { "security.protocol": "SASL_SSL", "compression.type": "zstd", "linger.ms": "5" }
}
```

`Client` passes settings to the underlying Kafka client unchanged. The adapter owns `enable.auto.commit`, `group.id`, `isolation.level` and partition assignment; setting them in `Client` is a startup error.

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | Bootstrap servers |
| `ConsumerMode` | `ConsumerGroup` | `ConsumerGroup` or `ShareGroup` |
| `GroupId` | The service name | Consumer or share group ID |
| `Sasl.Mechanism` | None | `Plain`, `ScramSha512`, `OAuthBearer` |
| `Sasl.TokenProvider` | None | `AwsMskIam`, `AzureEntra`, `GoogleCloud` for `OAuthBearer` |
| `PartitionCount` | `12` | Partitions on provisioned topics |
| `ReplicationFactor` | `3` | Replicas on provisioned topics |
| `KeyParallelism` | `64` | Maximum keys in flight per partition (consumer groups) |
| `MaxActiveKeys` | `10000` | Lanes kept in memory per consumer; idle lanes are evicted |
| `KafkaCommitInterval` | `00:00:05` | How often the database watermark is also committed to Kafka, for lag monitoring |
| `Client` | None | Kafka client settings passed through |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes` (default about 1 MB) |

## Topology mapping

| Logical element | Kafka |
|---|---|
| Integration event family `orders` | Topic `orders` |
| Remote command `inventory.release-stock` | Topic `inventory-commands` |
| Ordering key | Record key, so the producer's partitioner places one key in one partition |
| Subscribing service | Consumer group (or share group) named after the service |
| Topic template `pricing.{Region}.{Category}` | Topic `pricing` with the resolved topic in a header; or one topic per value when the set is small and declared |
| Broadcast to all instances | A unique consumer group per instance, reading from the latest offset |

Envelope fields map to record headers through the CloudEvents Kafka binding (`ce_id`, `ce_type`, `ce_source` and so on), with `traceparent` for trace context. The payload is sent exactly as stored in the outbox.

### Topics and filtering

Kafka cannot filter on the broker. With the default mapping, a subscriber to `pricing.au.*` reads every `PriceChanged` and the consumer host drops non-matching records by header, before deserialization. The alternative is one Kafka topic per value (`pricing.au`, `pricing.nz`), which removes read amplification but multiplies topics. Use it only for a small, declared set of values. The choice between the two is still an open design decision; measure subscriber read amplification against topic count for your data.

## Ordering and partitioning

The relay produces with the ordering key as the record key. Kafka keeps records with the same key in one partition, in order. Records without a key are spread across partitions and processed in parallel.

Changing a topic's partition count remaps keys to partitions. Records produced before and after the change for the same key can then be read by different consumers out of order. Size partitions for peak at creation, and if you must add partitions, drain the topic first.

### Key-parallel processing and watermark commits

A partition is not a single lane. Inside each partition, the consumer host runs one lane per active key: records for different orders run concurrently, records for the same order run one at a time, in offset order. See [diagram 7](/diagrams/07-partitioned-sequential-processing.html).

Because lanes finish out of order, the adapter never commits the offset of the last finished record. It commits the **watermark**: the offset below which every record is finished.

| Offset | 100 | 101 | 102 | 103 | 104 |
|---|---|---|---|---|---|
| Key | A | B | A | C | B |
| State | done | running | done | done | waiting for 101 |

The watermark is 101: record 101 is unfinished, so 102 and 103 are not yet covered by the committed offset even though they are done. When 101 finishes, the watermark jumps to 104.

When retries are scheduled for a key, that key is parked. Later records for it wait in memory up to a limit; past it, the consumer either pauses the partition or moves waiting records to the store's parked table, which lets the watermark advance. `OnPoison.ParkKey` (default) keeps the key blocked and raises an alert when retries run out; `OnPoison.SkipAndContinue` quarantines the record and releases the key.

### Offset-checkpoint dedupe (consumer groups only)

At T3–T4 the default dedupe strategy on consumer-group routes is the offset checkpoint. Instead of an inbox row per record, the adapter stores per partition:

- the contiguous watermark, and
- a compact set of completed offsets above it,

in your database, inside the handler's transaction. On restart or rebalance, the new owner reads the checkpoint, seeks to the watermark and skips the completed offsets. The completed set is what makes this correct with key-parallel processing: without it, records 102 and 103 in the example above would run again after a crash.

| Strategy | Writes per record | Works on |
|---|---|---|
| Inbox | One row per record per handler | Both modes |
| Offset checkpoint | One row per partition per transaction | Consumer groups only |
| Idempotent handler | None | Both modes; the handler must be naturally idempotent |

Batch handlers commit one transaction per batch with one checkpoint write, which is how the design targets 50,000 messages per second per instance for a simple handler (a target, not a measured result).

The Kafka-side committed offset is still updated, so consumer-lag tools keep working, but the database checkpoint is the authority. Ownership of a partition is fenced: a former owner that commits after losing the partition fails the fencing check and its transaction rolls back.

## Delayed delivery

Kafka has no delayed delivery. Scheduled messages, `ThenSchedule(...)` retries and saga timeouts wait in the store as outbox rows with a due time, and the relay produces them when due. On ordered routes, a scheduled retry keeps its key parked until it runs.

## Dedupe at the broker

The relay uses the idempotent producer, which removes duplicates caused by producer retries inside one session. Kafka transactions cover only Kafka-to-Kafka flows. Neither deduplicates by business key or covers a relay crash after send, so consumer dedupe stays the authority. See [idempotency](/guide/durability/idempotency).

## Dead letters and quarantine

Consumer groups have no dead-letter mechanism. Quarantine in your database is the record: the failing record is stored with its reason, the key is released or parked according to the poison policy, and operators replay or discard it with `dotnet sinew quarantine`.

Share groups on Kafka 4.4+ have a native DLQ topic. The adapter mirrors quarantined records there when it is configured, so Kafka tooling can see them, but replays go through quarantine. Amazon MSK supports up to 4.2 and Google Managed Kafka runs 3.7.1, so on those services plan on quarantine only.

## Long handlers

| Mode | Limit | What the adapter does |
|---|---|---|
| Consumer group | `max.poll.interval.ms`, 5 minutes by default | Keeps polling while handlers run; pauses partitions whose lanes are full, so the consumer is not evicted from the group |
| Share group | Record lock, 30 s by default | Renews the lock while the handler runs, up to `MaxLeaseRenewal` |

## Message size and claim check

Kafka's default maximum is about 1 MB. Raise `message.max.bytes` on the broker and topic only if you control both; otherwise payloads above `MaxMessageBytes` go through [claim check](/guide/durability/claim-check). At T4, high-volume routes can use the compact binary envelope.

## Managed Kafka notes

| Service | Versions | Notes |
|---|---|---|
| Amazon MSK | Kafka 3.8, 3.9, 4.0, 4.1, 4.2 | IAM auth works for .NET clients. Share groups are production-ready on 4.2 Standard brokers, not on Express brokers |
| Confluent Cloud | Managed by Confluent | SASL/PLAIN API keys or OAuth. Available on Azure, AWS and Google Cloud. Schema Registry pairs with the Avro codec |
| Event Hubs Kafka endpoint | Kafka protocol on Event Hubs | Standard, Premium and Dedicated tiers. The adapter reports consumer-group capabilities only. Message size 1 MB |
| Google Managed Service for Apache Kafka | Kafka 3.7.1 | No share groups. SASL/OAUTHBEARER, SASL/PLAIN or mTLS |

Startup checks the broker version reported by the cluster. A `ShareGroup` transport against a cluster older than 4.2 fails with the cluster version in the message.

## Multi-tenancy

The default is shared topics with the tenant in the envelope header and the tenant first in every ordering, dedupe and saga key. Consumers apply per-tenant weighted fair queueing across lanes. A cluster per tenant group is possible through the tenant catalog. A topic per tenant is avoided: topic and partition counts grow with tenants.

## Local development

```csharp
// AppHost
var kafka    = builder.AddKafka("Kafka");
var postgres = builder.AddPostgres("pg").AddDatabase("Inventory");
builder.AddProject<Projects.Inventory>("inventory").WithReference(kafka).WithReference(postgres);
```

`AutoProvision` creates topics with `PartitionCount` and a replication factor of 1 on a single-broker container. The container runs a current Kafka release, so share groups work locally even when your managed service does not offer them: run a startup test against the production broker version.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Broker unavailable | Relay backs off; outbox rows stay Ready |
| Consumer crashes after commit | Checkpoint restores the watermark and completed set; no record is applied twice |
| Rebalance | Old owner stops taking records, drains in-flight work within the drain timeout, commits and releases; the new owner seeks to the checkpoint |
| Poison record on an ordered route | Key parked; alert fires; other keys continue |
| Retention shorter than dedupe retention | Startup warning: a replay could bring back records whose dedupe records expired |
| Partition count changed | Per-key order not guaranteed across the change |

## Testing

`TestHost` with the in-memory transport covers ordering keys, batching and parking. The conformance kit runs the Kafka adapter against a container in both modes, kills consumers after commit and checks the watermark and completed-offset set. Run your own integration test against the managed service's broker version for authentication and share-group availability.

## Related

- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Idempotency](/guide/durability/idempotency)
- [Azure Event Hubs](/guide/transports/azure-event-hubs)
- [Batch handlers](/guide/handlers/batching)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [AWS reference architecture](/guide/cloud/aws)
