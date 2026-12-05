# Azure Event Hubs

The Event Hubs adapter consumes and produces partitioned event streams over AMQP. Use it for high-volume integration events and telemetry on Azure, such as `PriceChanged` to the search indexer, `ProductViewed` clickstream, or device telemetry, where per-key order, key-parallel consumers and offset-checkpoint dedupe matter more than per-message settlement. If you would rather use Kafka clients and tools against the same namespace, use the [Kafka adapter](/guide/transports/kafka) with the Event Hubs Kafka endpoint instead.

## Quick start

```bash
dotnet add package Sinew.Transport.EventHubs
```

```json
{
  "ConnectionStrings": {
    "Catalog": "Host=shop-catalog.postgres.database.azure.com;Database=catalog;Username=catalog-app",
    "EventHubs": "shop-stream.servicebus.windows.net"
  },
  "Sinew": {
    "ServiceName": "search-indexer",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Catalog" },
    "Transports": {
      "stream": { "Provider": "EventHubs", "ConnectionStringName": "EventHubs" }
    },
    "Routes": { "pricing.*": "stream", "storefront.*": "stream" },
    "ScaleTier": "T3"
  }
}
```

```csharp
[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]    // upsert by SKU and version
public sealed class IndexPriceChanges(ISearchIndex index) : IBatchHandler<PriceChanged>
{
    public ValueTask HandleAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct) =>
        index.UpsertPricesAsync(batch, ct);
}
```

## When to use it

| Good fit | Poor fit |
|---|---|
| Event streams of tens of thousands of messages per second | Commands with one consumer and per-message retries (use [Service Bus](/guide/transports/azure-service-bus)) |
| Per-key order (`Sku`, `OrderId`) with key-parallel consumers | Native scheduling, dedupe or dead-lettering |
| IoT and clickstream ingestion | Broker-side topic filtering |
| Replaying a retained stream into a projection | Long-running handlers that block a partition |

## Authentication

| Environment | Connection string value | Credential |
|---|---|---|
| AKS, Container Apps, Functions | Namespace host name only | `DefaultAzureCredential`: managed identity or AKS workload identity |
| User-assigned identity | Namespace only, plus `ManagedIdentityClientId` | That identity |
| Local against Azure | Namespace only | Azure CLI or Visual Studio sign-in |
| Tests | Full connection string with a shared access key | Shared access signature |

Grant `Azure Event Hubs Data Sender` to producers and `Azure Event Hubs Data Receiver` to consumers, scoped to the event hub.

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | Namespace host name or full connection string |
| `ManagedIdentityClientId` | None | User-assigned identity |
| `ConsumerGroup` | The service name | Event Hubs consumer group for this service |
| `StartPosition` | `Earliest` | Where a partition with no checkpoint starts: `Earliest` or `Latest` |
| `PartitionCount` | `8` | Partitions on provisioned event hubs. Changing the count later remaps keys to partitions, so plan for peak |
| `MaxBatchSize` | `500` | Events read per partition per receive |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes` (default 1 MB) |

## Topology mapping

| Logical element | Event Hubs entity |
|---|---|
| Integration event family `pricing` | Event hub `pricing` |
| Ordering key | Partition key (`Sku` for `PriceChanged`, `OrderId` for order events) |
| Subscribing service | Consumer group named after the service |
| Topic template `pricing.{Region}.{Category}` | Event hub `pricing`, resolved topic in an application property, filtered by the consumer |
| Broadcast to all instances | A per-instance reader that starts at the latest position and keeps no checkpoint |

Event Hubs cannot filter on the broker, so every consumer reads the whole family and the consumer host drops events that do not match its `[Subscribe]` pattern before deserialization. If a subscriber needs only a small slice of a large family, declare a separate family for it.

## Checkpoints and dedupe

Event Hubs has no per-message settlement. The adapter records progress as an **offset checkpoint** in your service's own database, in the same transaction as the handler's writes:

- Per partition it stores the contiguous watermark plus a compact set of completed offsets above it, because key-parallel processing finishes events out of order.
- On restart or partition handover, the new owner seeks to the watermark and skips completed offsets.
- Partition ownership uses the framework's lease and fencing service, so a slow former owner that commits late fails the fence and its work is discarded.

Because the checkpoint commits with the effects, no Blob Storage checkpoint store is needed and an event is never applied twice. This is the default dedupe strategy for Event Hubs at T3–T4. At T1–T2 the default is the inbox table, which also works.

## Ordering and key-parallel processing

Events with the same partition key land in the same partition in order. Inside a partition, the consumer host processes different keys concurrently and keeps one in-flight event per key. It commits only up to the lowest unfinished offset. A slow `Sku` therefore delays only its own events, and the watermark catches up when it finishes.

Retries keep the order: a failing event parks its key, later events for that key wait, and other keys continue. Past the in-memory limit for waiting events, the consumer pauses the partition or moves waiting events to the store's parked table. See [partitioning](/guide/messaging/partitioning).

## Delayed delivery, dead letters and long handlers

| Concern | Behaviour |
|---|---|
| Delayed delivery | None natively. Scheduled messages and retries wait in the store until due, then the relay sends them |
| Dead letters | None natively. Quarantine in the store is the only dead-letter record |
| Long handlers | There is no lock to renew. A long handler holds its key's lane; the partition keeps flowing for other keys until the in-memory limit is reached, then the partition is paused |
| Replay | Reset a consumer group's checkpoint through the operator API. Projection replays bypass dedupe explicitly and are rate-limited |

## Message size

Events are limited to 1 MB. Payloads above `MaxMessageBytes` go through [claim check](/guide/durability/claim-check) to Blob Storage. Telemetry routes can use the compact binary envelope to save bytes per event.

## Multi-tenancy

The default is one shared namespace with the tenant in the envelope. Consumers apply weighted fair queueing per tenant so one large seller cannot starve others. A namespace per tenant group is possible through the tenant catalog; an event hub per tenant is not recommended.

## Local development

`Sinew.Aspire` wires Kafka, RabbitMQ, the Service Bus emulator and PostgreSQL, but not Event Hubs. For local runs, either switch the `stream` transport to `Kafka` against a Kafka container in `appsettings.Development.json` (same partitioning semantics), or use a development namespace in Azure. Feature tests use the in-memory transport.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Namespace unavailable | Relay backs off; outbox rows stay Ready |
| Consumer crashes after commit | New owner seeks to the stored watermark and skips completed offsets; nothing is applied twice |
| Partition stolen during rebalance | Old owner drains within the drain timeout and releases its lease; late commits fail the fence |
| Hot key on one partition | Hot-key metric fires; other keys in the partition continue; consider bucketing the key's data |
| Retention shorter than an outage | Events expire before they are read. Startup compares retention with dedupe retention, but cannot recover expired events |

## Testing

Use `TestHost` with the in-memory transport; it honours ordering keys and batch handlers. Test offset-checkpoint recovery through the conformance kit, which kills consumers after commit and checks that no event is applied twice.

## Limits

| Limit | Value |
|---|---|
| Message size | 1 MB |
| Native dedupe, delay, dead-letter | None |
| Broker-side filtering | None |
| Kafka endpoint | Standard, Premium and Dedicated tiers |

## Related

- [Kafka](/guide/transports/kafka)
- [Azure reference architecture](/guide/cloud/azure)
- [Batch handlers](/guide/handlers/batching)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Scale tiers](/guide/hyperscale/scale-tiers)
