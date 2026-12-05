# Routing

Routing decides which transport, and which physical queue or topic, a message goes to. You declare routes once, in configuration, by matching message names against patterns. Feature code never names a broker, so moving `payments.*` from Azure Service Bus to RabbitMQ is a configuration change.

## Quick start

The reference platform uses Kafka for high-volume event streams and Azure Service Bus for payment commands, in the same service at the same time:

```json
{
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

`OrderPlaced` (`orders.order-placed`) now goes to Kafka; `AuthorizePayment` (`payments.authorize-payment`) goes to a Service Bus queue. Neither message's code mentions either broker.

## How it works

A message reaches its destination in one of four ways:

| Routing | Declared by | E-commerce example | Use for |
|---|---|---|---|
| Static route | `[Message]` name matched by a route pattern | `orders.*` → `events` | Most integration events and remote commands |
| Topic template | `[Topic("pricing.{Region}.{Category}")]` on the message | `PriceChanged` → `pricing.au.electronics` | Subscribers that care about a subset |
| Runtime topic | `PublishToTopicAsync("pricing.au.flash-sale", ...)` | A flash sale for one region | Destinations known only at runtime |
| All instances | `BroadcastToInstancesAsync(...)` | `InvalidatePriceCache` on every Catalog instance | Control messages to this service's instances |

This page covers static routes and the options you attach to them. Topics and broadcast have [their own page](/guide/messaging/topics-and-broadcast); a topic publish still uses the static route to pick the transport, then adds the topic within it.

At build time the source generator records every message name, its ordering key and topic template in the [manifest](/guide/security/manifest). At startup the host matches every name against the configured routes, checks each route's needs against its transport's capabilities, and refuses to start if anything is missing or ambiguous.

## Route patterns

Patterns match the stable name from `[Message("...")]`. Names are dot-separated segments; by convention the first segment is the owning service or message family (`orders`, `inventory`, `payments`).

| Pattern | Matches | Does not match |
|---|---|---|
| `orders.order-placed` | Exactly that name | `orders.order-cancelled` |
| `orders.*` | One segment after `orders.`: `orders.order-placed` | `orders.returns.requested` |
| `orders.#` | Zero or more segments: `orders.order-placed`, `orders.returns.requested` | `inventory.stock-reserved` |
| `#` | Everything (a catch-all) | — |

When several patterns match one name, the **most specific wins**:

1. An exact name beats any wildcard.
2. Otherwise, the pattern with more literal segments wins (`orders.returns.*` beats `orders.#`).
3. Otherwise, `*` beats `#`.

Two patterns that tie for the same name are a startup error, so a route never depends on configuration order.

```csharp
o.Route("orders.#").To("events");
o.Route("orders.returns.*").To("commands");              // returns workflow commands go to Service Bus
o.Route("orders.order-placed").To("events").Ordered();   // exact: wins over both
```

### Physical destinations

A route picks the transport. The adapter then maps the route to physical topology. By default the physical name is the message family, the first segment of the name:

| Message | Kind | Kafka | Azure Service Bus | RabbitMQ |
|---|---|---|---|---|
| `orders.order-placed` | Integration event | Topic `orders`, one consumer group per subscribing service | Topic `orders`, one subscription per subscribing service | Topic exchange `orders`, one queue per subscribing service |
| `payments.authorize-payment` | Remote command | Topic `payments`, consumed by the owner only | Queue `payments` | Queue `payments` |

Override the physical name with `.Destination(...)`, for example to give inventory commands their own Kafka topic so they never share partitions with inventory events:

```csharp
o.Route("inventory.release-stock").To("events").Destination("inventory-commands");
```

The adapter's own page lists its exact mapping (subscription names, consumer group names, exchange types). Auto-provisioning creates this topology in development only; in production export it with `dotnet sinew topology --format bicep|terraform` and apply it with your infrastructure pipeline. See [transports](/guide/transports/).

### Messages that need a route

| Message | Needs a route? | Without one |
|---|---|---|
| `IIntegrationEvent` | Yes | Startup error naming the message |
| Remote command (`ICommand` + `[Message]`, no local handler) | Yes | Startup error |
| Event handled on a durable `[LocalQueue]` | No; uses the durable-local transport | — |
| Local command, query, `IEvent` | No | — |

The test host routes everything to the in-memory transport, so tests need no route configuration.

## Multiple transports

A service can register any number of named transports and route different message families to each. Common reasons:

- **Different jobs.** Kafka for high-volume events with per-key order (`OrderPlaced`, `PriceChanged`); Service Bus queues for commands that need per-message settlement, scheduled delivery and a native dead-letter queue (`AuthorizePayment`, `VoidPayment`).
- **Migration.** Move one family at a time from RabbitMQ to Service Bus by changing one route.
- **Isolation.** A separate transport (or namespace) for telemetry so a clickstream burst cannot slow payment commands.

```csharp
o.AddTransport("events",    t => t.UseKafka("Kafka"));
o.AddTransport("commands",  t => t.UseAzureServiceBus("ServiceBus"));
o.AddTransport("telemetry", t => t.UseEventHubs("Telemetry"));

o.Route("orders.*").To("events");
o.Route("payments.*").To("commands");
o.Route("storefront.*").To("telemetry");
```

Each message type has exactly one route. The relay batches and sends per transport, so one slow broker delays only its own routes.

Consumers subscribe on the transport that carries the message. If Inventory consumes `orders.*` from Kafka and `inventory.release-stock` from the `inventory-commands` topic, it lists both routes in its own configuration. Producer and consumer must agree on the route; the manifest diff in CI shows a route change on either side.

## Route options

Options attach to a route in code. JSON configuration sets only the transport name; use code for the options below.

| Option | Default | Effect |
|---|---|---|
| `.To(transport)` | Required | The named transport |
| `.Destination(name)` | Message family | Physical topic or queue name |
| `.Ordered()` | Ordered when the message has an ordering key | Declares that the route requires per-key order; startup fails if no ordering key can be resolved |
| `.Sharded(shards)` | Not sharded | The relay hashes the ordering key to one of N shard destinations, each with one active consumer |
| `.OnPoison(policy)` | `OnPoison.ParkKey` on ordered routes | What happens when a message on an ordered route exhausts its retries |

### Ordered

A route is ordered when its messages have an ordering key: an `[OrderingKey]` property, a global `o.Ordering` rule, a key set on the publish, or the saga correlation ID. `.Ordered()` makes the requirement explicit, so that removing the key from the message later fails startup instead of silently losing order.

```csharp
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);
o.Route("orders.*").To("events").Ordered();
```

On an ordered route the consumer host runs one message per key at a time, retries keep the order, and analyzer SNW0302 rejects error actions that would requeue a message behind later ones. See [partitioning](/guide/messaging/partitioning).

### Sharded

Some brokers cannot keep per-key order across competing consumers: RabbitMQ classic queues, SQS standard queues, Kafka share groups. `.Sharded(n)` makes order possible on them. The relay hashes each message's ordering key to one of `n` shard destinations (for example `orders.0` to `orders.15`), and each shard has exactly one active consumer, leased cluster-wide.

```csharp
// RabbitMQ classic queues: shard by key so per-order order holds
o.Route("orders.*").To("events").Sharded(shards: 16);
```

Pick `n` for the parallelism you need across instances; within a shard the consumer still runs different keys in parallel. Changing `n` remaps keys to shards, so do it with a drain (see [partitioning](/guide/messaging/partitioning#changing-the-shard-count)).

### OnPoison

```csharp
o.Route("inventory.stock-changed").To("events").OnPoison(OnPoison.SkipAndContinue);
```

| Policy | When retries run out |
|---|---|
| `OnPoison.ParkKey` (default) | The message is quarantined and its key stays blocked; later messages for the key wait. An alert fires |
| `OnPoison.SkipAndContinue` | The message is quarantined and the key is released; later messages proceed |

Use `SkipAndContinue` when a later message supersedes an earlier one (a stock level, a price). Keep `ParkKey` when skipping would corrupt state (an order's lifecycle). Unordered routes always quarantine and continue.

## Startup capability checks

The framework owns delivery guarantees; each transport only declares what its broker does natively. At startup the host compares every route's needs with its transport's capabilities, fills the gaps it can from the database, and refuses to start when it cannot.

| Route needs | Transport lacks it | What the host does |
|---|---|---|
| Per-key ordering | Native per-key order across consumers | Uses `.Sharded(n)` if configured; otherwise refuses to start |
| Delayed delivery or scheduled retries | Native delayed delivery | Schedules in the store (outbox `due_at`); no error |
| Delay longer than the broker's maximum | `MaxDelay` too short | Holds the message in the store until it is within range; no error |
| Duplicate detection | Native deduplication | Uses the inbox, offset checkpoint or idempotent handler (always the authority anyway); no error |
| Dead-letter queue | Native dead-letter | Database quarantine is the record either way; no error |
| Payloads larger than the broker limit | `MaxMessageBytes` | Requires claim check for that route; refuses to start if not configured |
| Topic subscriber filters | Broker-side filtering | Filters on the consumer and reports read amplification; no error |
| Offset-checkpoint dedupe | Ordered log with one consumer per partition | Refuses to start (for example, a Kafka share-group route) |
| Dedupe retention covers broker redelivery | — | Warns when Kafka retention or Pub/Sub seek can outlive dedupe records |

Startup errors follow the same format as analyzer messages: what is wrong, which route, and how to fix it.

```text
Sinew could not start: 1 route cannot be satisfied.

  Route        orders.* -> events (RabbitMq, classic queues)
  Message      orders.order-placed (OrderPlaced)
  Needs        per-key ordering by OrderId ([OrderingKey] on OrderPlaced.OrderId)
  Transport    RabbitMq classic queues deliver to competing consumers with no per-key order
  Fix          one of:
                 - add .Sharded(n) to the route: o.Route("orders.*").To("events").Sharded(16)
                 - use quorum queues with single active consumer per shard
                 - route orders.* to a transport with per-key ordering (Kafka, Service Bus sessions)
```

```text
Sinew could not start: 1 route cannot be satisfied.

  Route        inventory.* -> events (Kafka, share group "inventory")
  Consumer     Inventory.ReserveStock, dedupe strategy OffsetCheckpoint
  Needs        an ordered log with one consumer per partition
  Transport    Kafka share groups deliver records from one partition to many consumers
  Fix          use [Dedupe(DedupeStrategy.Inbox)] on the handler, or consume this route
               with a consumer group instead of a share group
```

```text
Sinew started with 1 warning.

  Route        orders.* -> events (Kafka, topic "orders", retention 14 days)
  Consumer     Inventory.ReserveStock, dedupe strategy Inbox, retention 7 days
  Risk         an offset reset to more than 7 days ago would redeliver messages whose
               dedupe records have been deleted
  Fix          raise Sinew:Dedupe:RetentionDays to 14, or lower topic retention
```

The capability report is also printed by `dotnet sinew explain` and exposed as a startup log entry, so you can check a configuration before deploying.

## Inspecting a route with explain

`dotnet sinew explain <MessageType>` prints everything the framework decided about one message: its route, physical destination, ordering key, topic, transport capabilities and the pipeline stages in order.

```bash
dotnet sinew explain OrderPlaced
```

```text
OrderPlaced  (orders.order-placed v1, IIntegrationEvent)
  Delivery      Durable (outbox, relay mode Signal)
  Route         orders.* -> events (Kafka)        matched by pattern "orders.*"
  Destination   topic "orders"
  Ordering      key OrderId  (from [OrderingKey]); route ordered; native (Kafka partition key)
  Topic         none
  Expiry        none
  Capabilities  settlement OffsetCommit, ordering PerPartitionKey, native delay no,
                native dedupe no (idempotent producer only), DLQ no, max 1 MB
  Gaps filled   delayed retries -> store; dead letters -> quarantine table
  Subscribers   (from manifest)
                  inventory   Inventory.ReserveStock      dedupe Inbox      poison ParkKey
                  orders      Orders.CheckoutSaga         dedupe Inbox      poison ParkKey
  Publish path  Telemetry -> Unit of work (stage outbox row)
```

Run it in CI on changed messages, or locally when a message does not arrive where you expect. See [diagnostics](/guide/diagnostics).

## Limits

- **One route per message type.** A message is not fanned out to two transports. For dual publishing during a migration, use a bridge adapter (see [migrating from Wolverine](/introduction/from-wolverine)).
- **Routes are fixed at startup.** Changing a route needs a restart. Messages already in the outbox keep the route they were staged with.
- **Patterns match names, not types.** Renaming a `[Message]` name changes its route and breaks consumers; analyzer SNW0104 and the manifest diff flag it.
- **Physical limits are transport-dependent**: message size, delay range, partitions and subscriptions per topic. See each [transport page](/guide/transports/).

## Testing

The test host routes every message to the in-memory transport, so feature tests need no routes. To test routing itself:

```csharp
[Fact]
public async Task Payment_commands_go_to_the_commands_transport()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule(), o =>
    {
        o.AddTransport("commands", t => t.UseInMemory());
        o.Route("payments.*").To("commands");
    });

    var payments = host.StubTransport("commands");

    await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new StockReserved(orderId)));

    payments.Sent<AuthorizePayment>().Should().ContainSingle(c => c.OrderId == orderId);
}
```

For configuration checks, run `dotnet sinew explain` against the production configuration in CI; a route that cannot be satisfied fails the command with the same message the host would print.

## Related

- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
- [Partitioning and ordering](/guide/messaging/partitioning)
- [Transports and capabilities](/guide/transports/)
- [Configuration](/guide/configuration)
- [Diagnostics and explain](/guide/diagnostics)
- [Transport SPI design](/design/transport-spi)
