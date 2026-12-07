# Transports

A transport is the adapter between Sinew and a message broker. Each adapter declares what its broker can do natively, and the framework fills every gap from your database, so `OrderPlaced` is deduplicated, retried in order and quarantined the same way on Azure Service Bus, Kafka, RabbitMQ, Amazon SQS or Google Pub/Sub. This page explains the capability model, how gaps are filled, how to choose a transport, and what the conformance kit proves.

## Quick start

Reference the adapter package and name a transport in configuration. Routes map message-name patterns to it.

```bash
dotnet add package Sinew.Transport.Kafka
dotnet add package Sinew.Transport.AzureServiceBus
```

```json
{
  "ConnectionStrings": {
    "Orders": "Host=localhost;Database=orders;Username=orders",
    "Kafka": "localhost:9092",
    "ServiceBus": "shop-prod.servicebus.windows.net"
  },
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": {
      "orders.*":    "events",
      "inventory.*": "events",
      "payments.*":  "commands"
    }
  }
}
```

The same in code:

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Orders");
    o.AddTransport("events",   t => t.UseKafka("Kafka"));
    o.AddTransport("commands", t => t.UseAzureServiceBus("ServiceBus"));
    o.Route("orders.*").To("events");
    o.Route("inventory.*").To("events");
    o.Route("payments.*").To("commands");
});
```

Feature code does not change when you swap a provider. `PlaceOrderHandler` still calls `dispatcher.PublishAsync(new OrderPlaced(...), ct)`, and `ReserveStock` still implements `IEventHandler<OrderPlaced>`.

## How it works

Every durable message follows the same three steps whatever the broker:

1. The unit of work commits business rows and outbox rows in one database transaction.
2. The relay moves committed rows to the transport through `ITransportSender.SendBatchAsync`.
3. The consumer host receives the message, runs the handler and writes the dedupe record in one transaction, then settles the message with the broker (`CompleteAsync`, `RetryLaterAsync` or `RejectAsync`).

The transport adapter only does broker I/O: send a batch, receive, settle, renew a lease and map logical routes to physical topology. Guarantees such as dedupe, retries, ordering and quarantine belong to the framework. See [durability](/guide/durability/) for the outbox and [transport SPI design](/design/transport-spi) for the interfaces.

## The capability model

Each adapter publishes a `TransportCapabilities` record. The host reads it at startup and decides, per route, whether to use a native broker feature or the framework's own mechanism.

```csharp
public sealed record TransportCapabilities(
    SettlementModel Settlement, OrderingModel Ordering, bool NativeDeduplication, TimeSpan? DeduplicationWindow,
    bool NativeDelayedDelivery, TimeSpan? MaxDelay, bool NativeDeadLetter, bool LeaseRenewal,
    int MaxMessageBytes, bool BrokerSideFiltering, bool PerKeyOrderingAcrossConsumers);
```

| Capability | Meaning |
|---|---|
| `Settlement` | How a message is acknowledged: per message (lock, ack, delete), per record lease, or by committing an offset |
| `Ordering` | Whether and how the broker orders messages: none, per session or group, per partition |
| `NativeDeduplication`, `DeduplicationWindow` | Broker-side duplicate detection and its window |
| `NativeDelayedDelivery`, `MaxDelay` | Whether the broker can hold a message until a due time, and for how long |
| `NativeDeadLetter` | Whether the broker has a dead-letter queue or topic |
| `LeaseRenewal` | Whether a consumer can extend its lock or visibility while a handler runs |
| `MaxMessageBytes` | Largest message the broker accepts; sets the claim-check threshold |
| `BrokerSideFiltering` | Whether subscribers can filter topics at the broker |
| `PerKeyOrderingAcrossConsumers` | Whether the broker keeps per-key order when several consumers compete |

Some adapters report different capabilities per mode. Kafka consumer groups order by partition; Kafka share groups do not order at all. SQS standard queues and FIFO queues differ in the same way. The startup error names the mode it evaluated, for example `Kafka, share group`.

### Capabilities by transport

Settlement, ordering and leases:

| Transport | Settlement | Native ordering | Long handlers |
|---|---|---|---|
| [Azure Service Bus](/guide/transports/azure-service-bus) | Peek-lock complete / abandon | Sessions | Lock renewal (lock max 5 min) |
| [Azure Storage Queues](/guide/transports/azure-storage-queues) | Delete, or change visibility | None | Visibility renewal by `UpdateMessage`, up to `MaxLeaseRenewal` |
| [Azure Event Hubs](/guide/transports/azure-event-hubs) | Offset checkpoint | Partition key | Partition paused; no lock |
| [RabbitMQ](/guide/transports/rabbitmq) | ack / nack | Single active consumer, consistent-hash exchange | `consumer_timeout` (30 min default) |
| [Kafka](/guide/transports/kafka), consumer groups | Offset commit (watermark) | Partition key | `max.poll.interval.ms` (5 min default); partition paused |
| [Kafka](/guide/transports/kafka), share groups | Per-record accept / release / reject / renew | None | Record lock (30 s default, renewable) |
| [Amazon SQS](/guide/transports/amazon-sqs-sns), standard | Delete / visibility timeout | None | Visibility extension (0 s–12 h) |
| [Amazon SQS](/guide/transports/amazon-sqs-sns), FIFO | Delete / visibility timeout | Message group | Visibility extension (0 s–12 h) |
| [Google Pub/Sub](/guide/transports/google-pubsub) | ack / nack | Ordering keys (set on the subscription) | Ack deadline extension (10–600 s per extension) |
| [MQTT](/guide/transports/mqtt) | Protocol acknowledgement | Per topic, single subscriber | None |
| [Dapr](/guide/transports/dapr) | Sidecar response | Reported as none | None |
| [Database queues](/guide/transports/database-queues) | Row lease | Per key | Lease renewal |
| [In-memory, durable-local](/guide/transports/in-memory) | In process | Keyed lanes | Not needed |

Dedupe, delay, dead letters and size:

| Transport | Native dedupe | Native delay | Native dead letter | Max message |
|---|---|---|---|---|
| Azure Service Bus | Duplicate detection, 20 s–7 days (Standard, Premium) | Scheduled messages | DLQ | 256 KB Standard; Premium 1 MB default, up to 100 MB over AMQP |
| Azure Event Hubs | None | None | None | 1 MB |
| RabbitMQ | Streams only (publisher dedupe) | Quorum queues 4.4; otherwise TTL + dead-letter exchange | Dead-letter exchange | Broker-configured |
| Kafka | Idempotent producer and transactions (Kafka to Kafka only) | None | Consumer groups: none. Share groups: DLQ topic (4.4+) | About 1 MB by default |
| Amazon SQS / SNS | FIFO: 5-minute window | `DelaySeconds` ≤ 15 min | Redrive to a DLQ | SQS 1 MiB; SNS 256 KiB default, configurable to 1 MiB |
| Google Pub/Sub | Exactly-once subscriptions (pull, same region) | None | Dead-letter topic, best effort | 10 MB data; 100 attributes |
| MQTT | None | None | None | Broker-dependent |
| Dapr | Reported as none | Reported as none | Reported as none | Component-dependent |
| Database queues | Message ID key | `due_at` column | Quarantine table | Database-bound |
| In-memory | Not needed | Yes | Quarantine | Unbounded |

`dotnet sinew explain OrderPlaced` prints the capabilities the host used for a route, together with the ordering key, topic and pipeline.

## How gaps are filled

The framework always owns the guarantee. A native feature is used when it exists, but only to save work.

| Concern | Native feature used when present | Framework fallback, and the authority |
|---|---|---|
| Duplicates | Service Bus duplicate detection, SQS FIFO deduplication ID, Kafka idempotent producer, Pub/Sub exactly-once | Inbox row, offset checkpoint or idempotent handler, committed with the handler's effects. Always the authority, even when the broker dedupes. See [idempotency](/guide/durability/idempotency) |
| Delayed delivery and retries | Service Bus scheduled messages, SQS `DelaySeconds`, RabbitMQ 4.4 quorum delays | Outbox rows with a `due_at` time, in time buckets. The relay hands a message to the broker's scheduler only for the final hop. See [scheduling](/guide/messaging/scheduling) |
| Ordering | Service Bus sessions, Kafka partition key, SQS FIFO message group, Pub/Sub ordering keys, RabbitMQ single active consumer per shard | The consumer host's keyed scheduler (one in-flight message per key), plus sharded publishing for brokers with no per-key order. See [partitioning](/guide/messaging/partitioning) |
| Dead letters | Native DLQ | Database [quarantine](/guide/durability/quarantine) is the record. Messages the broker dead-letters on its own are read back into quarantine, so operators use one tool |
| Long handlers | Lock renewal, visibility or ack-deadline extension | Where nothing can be renewed, the adapter pauses the partition and keeps the client session alive |
| Large payloads | Premium Service Bus up to 100 MB | [Claim check](/guide/durability/claim-check): the body goes to Blob Storage, S3 or Cloud Storage and the envelope carries a reference |
| Topic filtering | Service Bus filters, RabbitMQ bindings, SNS filter policies, Pub/Sub attribute filters, MQTT wildcards | Consumer-side filter (Kafka, Event Hubs): every subscriber reads the whole family. See [topics](/guide/messaging/topics-and-broadcast) |

### Startup checks

At startup the host compares every route's needs with its transport's capabilities and refuses to start when they do not fit. Examples:

- An ordered route (`OrderPlaced` keyed by `OrderId`) on a transport without native ordering and without `.Sharded(n)`.
- `[Dedupe(DedupeStrategy.OffsetCheckpoint)]` on a Kafka share-group route or an SQS queue. Offset checkpoints need one consumer per partition that owns a contiguous range of offsets.
- `Dedupe.RetentionDays` shorter than the broker's redelivery or replay horizon (Kafka retention, SQS retention, Pub/Sub seek window). This one is a warning unless `Startup.FailOnWarnings` is `true`.

For ordered routes, the host picks native ordering when the transport has it, otherwise sharded publishing, and otherwise refuses to start.

## Common transport options

Every transport entry accepts these keys. Provider-specific keys are on each transport page.

| Key | Default | Meaning |
|---|---|---|
| `Provider` | Required | One of `AzureServiceBus`, `EventHubs`, `RabbitMq`, `Kafka`, `AmazonSqs`, `GooglePubSub`, `Mqtt`, `Dapr`, `PostgreSqlQueue`, `SqlServerQueue`, `InMemory`, `DurableLocal` |
| `ConnectionStringName` | Provider-specific | Name in `ConnectionStrings`. Never put the connection string itself in the `Sinew` section |
| `AutoProvision` | `true` in the `Development` environment, `false` otherwise | Create missing queues, topics and subscriptions at startup through `ProvisionAsync` |
| `MaxMessageBytes` | The broker limit in the tables above | Payloads above it go through claim check. Lower it to leave room for headers |
| `ScheduleHandOffWindow` | `00:05:00` | How far ahead of the due time the relay hands a scheduled message to a broker with native delay. Ignored by transports without it |
| `MaxLeaseRenewal` | `00:30:00` | How long the adapter keeps renewing a lease for one message before it lets the lease lapse and treats the attempt as timed out |

`Consumers.MaxConcurrency` from the [configuration page](/guide/configuration) caps concurrent handler executions per listener on every transport.

## Topology: routes, destinations and subscriptions

A route maps logical message names to a transport. The adapter maps each route to physical topology using these default names:

| Logical element | Default physical name | Example |
|---|---|---|
| Integration events of a family | Topic or exchange named after the family (first segment of the `[Message]` name) | `orders.order-placed` → `orders` |
| Remote commands of a family | Queue named `<family>-commands` | `AuthorizePayment` (`payments.authorize-payment`) → `payments-commands` |
| Subscriber | One subscription, consumer group or queue per consuming service | Inventory on `orders`: Service Bus subscription `inventory`; Kafka group `inventory`; SQS queue `inventory-orders` |
| Sharded route | One destination per shard | `.Sharded(16)` on `orders` → `orders-00` … `orders-15` |

Override a physical name with `.Destination(...)` on the route when you adopt existing topology:

```csharp
o.Route("inventory.release-stock").To("events").Destination("inventory-commands");
```

The consuming service's name comes from `Sinew:ServiceName`, which defaults to the entry assembly name. Inside a subscription, each handler of a message is still an independent consumer with its own dedupe record, retries and quarantine.

### Provisioning versus topology export

`AutoProvision` creates topology for development and tests only. In production, export topology from the manifest and apply it through your infrastructure pipeline, so queues, subscriptions and filters are reviewed like any other infrastructure change:

```bash
dotnet sinew manifest --output artifacts/orders.manifest.json
dotnet sinew topology --format bicep     > infra/orders-messaging.bicep
dotnet sinew topology --format terraform > infra/orders-messaging.tf
```

The export includes queues, topics, subscriptions, filters derived from `[Subscribe]` patterns, Service Bus session and duplicate-detection settings, SQS FIFO and redrive settings, Pub/Sub ordering and filters, and Kafka topics with partition counts. See the cloud pages for examples: [Azure](/guide/cloud/azure), [AWS](/guide/cloud/aws), [Google Cloud](/guide/cloud/google-cloud).

## Choosing a transport

Start from the delivery need of each route, not from one broker for everything. A service can use several transports at once; the e-commerce Orders service sends payment commands over Service Bus and publishes order events to Kafka.

| Need | First choice | Why |
|---|---|---|
| Commands with one consumer, low to medium volume | Service Bus queue, SQS, RabbitMQ quorum queue | Per-message settlement, native DLQ, lock or visibility renewal |
| Commands that must run in order per key | Service Bus sessions, SQS FIFO, Pub/Sub ordering keys | Native per-key order across competing consumers |
| Integration events, moderate fan-out | Service Bus topics, SNS → SQS, Pub/Sub topics, RabbitMQ topic exchange | Broker-side filters for [topics](/guide/messaging/topics-and-broadcast) |
| High-volume ordered event streams (T3–T4) | Kafka consumer groups, Event Hubs | Partitions, key-parallel consumers and offset-checkpoint dedupe without a row per message |
| High-volume work queue, no order | Kafka share groups (4.2+) | Per-record settlement and more consumers than partitions |
| Device telemetry | MQTT, Event Hubs | Device protocols, firehose ingestion |
| No broker yet (T1) | PostgreSQL or SQL Server queue | Uses the database you already run |
| Broker without a native adapter (NATS, Kinesis, EventBridge) | Dapr | Every broker Dapr supports |
| Tests and modular monoliths | In-memory, durable-local | No infrastructure |

### By cloud

| Route kind | Azure | AWS | Google Cloud |
|---|---|---|---|
| Commands, one consumer | Service Bus queues; sessions for order | SQS standard; SQS FIFO for order; fair queues for tenant isolation | Pub/Sub with ordering keys |
| Integration events | Service Bus topics; Event Hubs | SNS → SQS fan-out with filter policies; Amazon MSK | Pub/Sub topics with attribute filters; Managed Service for Apache Kafka |
| Kafka | Event Hubs Kafka endpoint; Confluent Cloud | Amazon MSK (Kafka 3.8–4.2) | Managed Kafka (Kafka 3.7.1, no share groups) |
| RabbitMQ | Self-hosted or marketplace | Amazon MQ for RabbitMQ (4.2–4.3, `mq.m7g`, no streams) | Self-hosted or marketplace |
| Delayed delivery hand-off | Service Bus scheduled messages | SQS `DelaySeconds` (≤ 15 min) | None; the store schedules (Cloud Tasks optional) |

### Questions that settle most choices

1. **Do you need per-key order with several consumers?** Pick a transport that has it natively, or plan for `.Sharded(n)` on RabbitMQ classic queues, SQS standard queues and MQTT. Kafka share groups never order.
2. **Will you exceed about 20,000 messages per second per service?** At T3 and above, Kafka or Event Hubs with offset-checkpoint dedupe avoids an inbox row per message.
3. **How large are payloads?** Anything that can exceed the limit in the table goes through claim check. Plan the blob store and its encryption.
4. **How long do handlers run?** Lock and visibility limits differ by broker. Handlers longer than a few minutes belong on a transport with renewal, or the work should move to a workflow engine.
5. **What does your platform team already operate?** A managed broker you know beats a better one you do not.

## Conformance kit

"Pluggable" means every adapter passes the same conformance kit. It runs against a real broker (container or cloud) and covers:

- Happy path, batch send and batch consume.
- Kill the relay after send; kill the consumer after commit; expire leases.
- Duplicate messages and concurrent duplicate API commands.
- Ordering per key under key-parallel consumption, when the adapter advertises ordering.
- Lock renewal on long handlers.
- Hostile ingress: oversized, deep, unknown type, forged tenant.
- Replay and redrive authorization.
- Topic filters for every advertised wildcard form.

Third-party adapter authors run the kit by deriving from `TransportConformanceTests<TFixture>` in `Sinew.Testing`, where the fixture starts the broker and creates the `ITransport`. An adapter that fails a test for a capability it advertises fails the kit; an adapter may instead stop advertising the capability, and the framework then fills the gap.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Broker unavailable | Outbox rows stay Ready; the relay backs off. Nothing committed is lost. Alert on oldest outbox age |
| Lease or lock lost mid-handler | The handler's token is cancelled, its transaction rolls back, and the broker redelivers. The dedupe record makes a late commit harmless |
| Message over the broker limit | Sent through claim check. If claim check is not configured, the relay quarantines the row with reason `TooLarge` instead of retrying forever |
| Broker dead-letters a message itself | The adapter reads it back into quarantine with the broker's reason |
| Route needs a capability the transport lacks | The host refuses to start and names the route, the capability and the fixes |

## Testing

Feature tests use the in-memory transport through `TestHost`; they do not need a broker:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
await host.ExecuteAndWaitAsync(() => host.SendAsync(new PlaceOrder(cartId, shipTo)));
host.Published<OrderPlaced>().Should().ContainSingle();
```

To keep one real transport and replace another, call `host.StubTransport("commands")`. To prove that production configuration starts, run an integration test that loads `appsettings.Production.json` with the transports replaced by `InMemory`; startup capability checks still run against the declared provider modes. Run the conformance kit only when you write or change an adapter.

## Related

- [Routing](/guide/messaging/routing)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
- [Claim check](/guide/durability/claim-check)
- [Transport SPI design](/design/transport-spi)
- [Hosting](/guide/hosting)
