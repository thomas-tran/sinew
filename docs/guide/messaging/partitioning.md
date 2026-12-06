# Partitioned sequential processing

::: tip Built part
Per-key ordering on a consumer is built as `OrderedByKey`: see [Ordered processing](/guide/messaging/ordered-processing). This page is the wider design, including shard lanes and parked keys, which are not built.
:::

Some messages must be processed one at a time and in order: every lifecycle event of one order, every stock change of one SKU, every message one saga instance handles. Messages about different keys should still run in parallel. Sinew gives you both on every transport, including transports with no per-key ordering of their own, and keeps the order when a message fails and is retried.

This page explains how to declare an ordering key, how the framework picks a strategy for each transport, and the limits you need to plan for. The [partitioned sequential processing diagram](/diagrams/07-partitioned-sequential-processing.html) shows the whole design: shards, leases, keyed lanes and parked keys.

## Quick start

```csharp
// 1. Declare the key on the message
[Message("inventory.stock-changed", Version = 1)]
public sealed record StockChanged([property: OrderingKey] string Sku, int Available) : IIntegrationEvent;

// 2. Or declare one rule for a family of messages
public interface IOrderEvent { Guid OrderId { get; } }

builder.Services.AddSinew(o =>
{
    o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);

    // 3. On a broker without per-key order across consumers, shard by key
    o.Route("orders.*").To("events").Sharded(shards: 16);
});

// 4. In-process background work, ordered per key
[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<OrderConfirmed> { /* ... */ }
```

The handlers do not change. Two `StockChanged` messages for `SKU-1` never run at the same time and always run in publish order; a `StockChanged` for `SKU-2` runs alongside them.

## How it works

Ordering is enforced at two levels, and you get both automatically:

1. **Getting messages for one key to one consumer, in order.** The broker does this natively when it can (a Kafka partition key, a Service Bus session). When it cannot, the relay shards messages by key so that each shard has exactly one active consumer.
2. **Running one message per key at a time inside that consumer.** The consumer host's keyed scheduler keeps a lane per active key. Each lane runs one message at a time; different lanes run in parallel.

Level 2 is what makes ordering hold with high parallelism: one Kafka partition can carry thousands of orders, and the consumer processes different orders concurrently while keeping each order's events in sequence.

## The ordering key

The key is resolved in this order; the first match wins:

| # | Source | Example |
|---|---|---|
| 1 | Set explicitly on the publish | `PublishAsync(evt, o => o.OrderingKey = evt.Sku, ct)` |
| 2 | The `[OrderingKey]` property on the message | `[property: OrderingKey] Guid OrderId` |
| 3 | A global rule | `o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId)`, `o.Ordering.ByTenant()`, `o.Ordering.ByProperty("OrderId", "Id")` |
| 4 | The saga correlation ID, for messages a saga handles | `CheckoutSaga` correlated by `OrderId` |

A message with no key is unordered and runs fully in parallel.

**Global rules** save you from repeating `[OrderingKey]` on every message:

```csharp
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);   // every message implementing IOrderEvent
o.Ordering.ByProperty("OrderId", "Id");               // any message with an OrderId property, else Id
o.Ordering.ByTenant();                                // per tenant: one tenant's messages in sequence
```

The generator emits the accessors, so no reflection runs at dispatch. `ByProperty` is resolved at build time against each message type; a message with neither property is unordered.

**One key per message.** Analyzer SNW0301 fails the build when a message has more than one `[OrderingKey]`. If you need ordering by a combination (`OrderId` within a tenant), the tenant is already part of every key (see [multi-tenancy](/guide/multi-tenancy)); for other combinations, add a computed property and mark it.

**Saga messages are keyed by correlation ID.** Because rule 4 applies to every message a saga handles, one saga instance never processes two messages at once. `PaymentAuthorized` and the 15-minute timeout for the same order cannot race, so optimistic-concurrency conflicts disappear in normal operation. The concurrency check stays as a safety net (see [sagas](/guide/sagas#concurrency)).

::: tip Choosing a key
Use the identity of the thing whose state the handler changes: the order, the SKU, the customer's loyalty account. A coarser key (the tenant, the warehouse) serializes more work than needed; a finer key (the order line) does not protect the state you change.
:::

## Scopes

| Scope | How it works | Use |
|---|---|---|
| In-process | Keyed lanes in a local queue: `[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]` | Background work inside one service |
| Consumer, any transport | The consumer host's keyed scheduler: one in-flight message per key, many keys in parallel | Every ordered route; inside each Kafka partition (key-parallel) |
| Native broker ordering | Service Bus session ID, Kafka partition key, SQS FIFO message group, RabbitMQ single active consumer per shard | Preferred whenever the broker supports it |
| Sharded publishing | The relay hashes the key to one of N shard destinations, and each shard has one active consumer | Brokers with no per-key ordering across competing consumers |
| Cluster-wide shard ownership | Shards are leased to instances by the same lease and fencing service the relay uses; scale-out rebalances with a drain handoff | Sharded publishing with automatic failover |

The outbox itself is partitioned by a hash of the ordering key, with one relay lease per partition, so messages for one key leave the producer in commit order even when several relay workers run.

## Native ordering or sharding

At startup the host chooses, per route:

1. **Native ordering** when the transport can order by key across consumers. The ordering key becomes the Kafka partition key, the Service Bus session ID, or the SQS FIFO message group ID.
2. Otherwise **sharded publishing**, when the route has `.Sharded(n)`.
3. Otherwise it **refuses to start**, with a message naming the route and the fixes.

| Transport | Per-key ordering | What the framework uses |
|---|---|---|
| Kafka consumer groups, Event Hubs | Per partition | Native: key → partition; key-parallel inside each partition |
| Kafka share groups | None | Sharded publishing, or refuse |
| Azure Service Bus | Sessions | Native: key → session ID |
| RabbitMQ classic queues | None across competing consumers | Sharded publishing with single active consumer per shard |
| RabbitMQ quorum queues with single active consumer | Per queue | Sharded publishing (one queue per shard) |
| Amazon SQS FIFO | Per message group | Native: key → message group ID |
| Amazon SQS standard | None | Sharded publishing, or refuse |
| Database queues | Per key in the claim query | Native |

```csharp
// RabbitMQ classic queues have no per-key order across competing consumers: shard by key
o.Route("orders.*").To("events").Sharded(shards: 16);
```

With `.Sharded(16)`, the relay sends each `orders.*` message to one of 16 shard destinations (`orders.0` … `orders.15`) chosen by a stable hash of the key. Each shard is leased to one instance at a time. With four instances, each owns about four shards; within each shard, the keyed scheduler still runs different orders in parallel.

### Changing the shard count

The hash maps keys to shards using the shard count, so changing `n` moves keys between shards. To change it safely:

1. Stop publishing to the route (pause the relay for it) or accept a short ordering window.
2. Drain every shard.
3. Deploy the new count.
4. Resume.

Choose a count with headroom: the number of shards caps how many instances can share the route.

## One lane per key, not per slot

Some frameworks hash keys into a fixed number of slots, so unrelated orders that share a slot wait for each other. Sinew keeps a **lane per active key**:

| | Fixed slots (hash mod N) | Lane per active key |
|---|---|---|
| Head-of-line blocking | Unrelated keys in one slot block each other | Only messages for the same key wait |
| Slow or failing key | Delays every key in its slot | Delays only itself |
| Memory | Fixed | Bounded by `MaxActiveKeys`; idle lanes evicted |
| Retry behaviour | Redelivery can reorder unless the slot is blocked | The key is parked until its message succeeds or the poison policy releases it |

Ready lanes are served round-robin, with per-tenant weighted fair queueing on top, so one large seller's backlog cannot starve other sellers. See [admission and fairness](/guide/hyperscale/admission).

## Retries keep the order

When a message for key K fails and is scheduled for retry, **key K is parked**:

1. The failed message waits for its retry time (backoff with jitter).
2. Later messages for K wait behind it, in order.
3. Other keys carry on.
4. When the retry succeeds, K's lane resumes with the next waiting message.

Waiting messages stay in memory up to `MaxWaitingMessages`. Past that limit, the consumer does one of two things, set by `Overflow`:

- **Pause** (default): it pauses the shard or partition, so the broker holds the backlog. Other partitions keep flowing.
- **Park in the store**: it moves the waiting messages to the store's parked table and settles them with the broker. They are replayed in order when the key resumes. Use this on brokers where a paused partition would trigger a rebalance or a lock timeout.

Inline retries (`RetryInline`, `RetryWithCooldown`) hold the message and its lane; they do not park the key. Scheduled retries (`ThenSchedule`) park it.

### Error actions on ordered routes

Analyzer SNW0302 rejects error actions that break per-key order on an ordered route. Requeueing a failed message to the back of a broker queue would let the next message for the same key overtake it. Use `ThenSchedule`, which parks the key, instead:

```csharp
o.Errors.For<StockChanged>()
    .On<DbUpdateConcurrencyException>().RetryInline(3)
    .On<TimeoutException>().ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter());
```

### Poison policy

When retries run out, the route's poison policy decides what happens to the key:

| Policy | Effect | Use for |
|---|---|---|
| `OnPoison.ParkKey` (default) | The message is quarantined; the key stays blocked; an alert fires | State machines where skipping a message corrupts state: order lifecycle, payments |
| `OnPoison.SkipAndContinue` | The message is quarantined; the key is released | Snapshots where the next message supersedes this one: stock levels, prices |

```csharp
o.Route("inventory.stock-changed").To("events").OnPoison(OnPoison.SkipAndContinue);
```

A parked key resumes when an operator replays or discards the quarantined message (see [quarantine](/guide/durability/quarantine)). Replaying runs it first, before the messages waiting behind it.

::: warning
`ParkKey` means one bad message stops one order until someone acts. That is the safe default for an order's lifecycle, but it needs an alert on parked keys and a runbook entry. Which default suits each flow is a business decision; record it with the route.
:::

## Rebalancing

When instances scale out or in, shards (or Kafka partitions) move between them. The handoff is a drain, not a cut:

1. The old owner stops taking new messages for the shard.
2. It finishes in-flight work within the drain timeout and commits.
3. It releases the lease.
4. The new owner acquires the lease and starts.

A slow former owner that commits after its lease expired fails the **fencing check**: every commit carries the lease's fencing token, and the store rejects a token older than the current one. Its work is discarded and redone by the new owner, instead of being applied twice.

Parked keys move with the shard: their messages are either still on the broker (paused) or in the parked table, which the new owner reads.

## Options

| Option | Default | Effect |
|---|---|---|
| `o.Ordering.ByMessage<T>(selector)` | None | Ordering key for every message assignable to `T` |
| `o.Ordering.ByProperty(params string[] names)` | None | Ordering key from the first property found |
| `o.Ordering.ByTenant()` | Off | Tenant as the ordering key when no other key applies |
| `o.Ordering.MaxActiveKeys` | 10,000 per consumer | Lanes kept in memory; beyond it, new keys wait for a lane and idle lanes are evicted first |
| `o.Ordering.MaxWaitingMessages` | 1,000 per consumer | Messages buffered behind parked or busy keys before `Overflow` applies |
| `o.Ordering.Overflow` | `OrderingOverflow.Pause` | `Pause` the shard or partition, or `Park` waiting messages in the store |
| `o.Ordering.DrainTimeout` | 30 seconds | How long an owner finishes in-flight work during a rebalance |
| `.Ordered()` on a route | Ordered when a key resolves | Fails startup if no key can be resolved |
| `.Sharded(shards)` on a route | Not sharded | Number of shard destinations |
| `.OnPoison(policy)` on a route | `OnPoison.ParkKey` | Poison policy for ordered routes |
| `[LocalQueue(Ordered = true, MaxParallelism = n)]` | `Ordered = false` | Keyed lanes in a local queue; `MaxParallelism` caps concurrent lanes |

## Throughput limits

Ordering has a cost you can calculate:

- **One key runs at one message per handler duration.** A handler that takes 20 ms caps one order at 50 messages per second, however many instances you run.
- **A route runs at most `active keys × 1 / handler duration`,** capped by consumer concurrency, shard count and partitions.
- **Sharded routes cap instance parallelism at the shard count.** 16 shards can spread across at most 16 instances.
- **Kafka partitions cap consumer instances per group,** but key-parallel processing means one instance can still run many keys of a partition concurrently.

| Handler duration | Max per key | Keys needed for 10,000 msg/s |
|---|---|---|
| 5 ms | 200 msg/s | 50 |
| 20 ms | 50 msg/s | 200 |
| 100 ms | 10 msg/s | 1,000 |

These are arithmetic, not measurements. Measure your own handler durations.

## Hot keys

A flash sale can put 50 times normal traffic on one SKU. Ordering by SKU would serialize the whole sale on one lane. The answer is to change the data, not the framework:

- **Detect.** A per-key metric flags skew: one key with a far larger share of messages or lane time than the others.
- **Bucket.** Keep a hot SKU's stock in N bucket rows. A reservation takes from one bucket chosen by hash and falls back to the others; when no single bucket has enough, it splits the quantity across buckets in one transaction. The sale is not serialized on one row lock and never reports a false out-of-stock. A background job rebalances the buckets.
- **Key by order, not by SKU,** for `ReserveStock`: the reservation is a conditional update that needs no ordering per SKU. Order only what really needs order.

See [scale tiers](/guide/hyperscale/scale-tiers) for when bucketing is switched on.

## Failure behaviour

| Failure | Behaviour | Invariant kept |
|---|---|---|
| Handler fails, retry scheduled | Key parked; later messages for the key wait; other keys continue | Per-key order |
| Retries exhausted, `ParkKey` | Message quarantined; key blocked; alert | Per-key order; no message skipped silently |
| Retries exhausted, `SkipAndContinue` | Message quarantined; key released | Later messages run; the skip is recorded |
| Waiting messages exceed the limit | Partition paused, or messages parked in the store | Bounded memory |
| Instance crashes | Lease expires; another instance takes the shard; uncommitted work is redelivered and deduplicated | Per-key order; effects once |
| Slow owner commits after losing the lease | Fencing check rejects the commit | No double application |
| Transport cannot order and route is not sharded | Host refuses to start | No silent reordering |
| Region failover | Order is guaranteed within a region; keys in flight at failover may reorder across the boundary | See [cells and regions](/guide/hyperscale/cells-and-regions) |

## Testing ordering

The test host runs the real keyed scheduler on the in-memory transport. Deliver messages concurrently and assert the handling order per key.

```csharp
[Fact]
public async Task Stock_changes_for_one_sku_are_handled_in_order()
{
    var log = new HandledLog();   // test double: records (Sku, Available) as handlers run
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddInventoryModule();
        s.AddSingleton(log);
    });

    await host.ExecuteAndWaitAsync(async () =>
    {
        for (var i = 1; i <= 50; i++)
        {
            await host.DeliverAsync(new StockChanged("SKU-1", i));
            await host.DeliverAsync(new StockChanged("SKU-2", i));
        }
    });

    log.For("SKU-1").Should().BeInAscendingOrder();
    log.For("SKU-2").Should().BeInAscendingOrder();
    log.MaxConcurrencyPerKey.Should().Be(1);
}
```

Test the retry and poison behaviour by making the handler fail for one message:

```csharp
[Fact]
public async Task A_failing_message_parks_its_key_but_not_others()
{
    // The test double handler throws once for the message that matches
    var log = new HandledLog { FailOnceWhen = m => m.Available == 2 };
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddInventoryModule();
        s.AddSingleton(log);
    });

    await host.DeliverAsync(new StockChanged("SKU-1", 1));
    await host.DeliverAsync(new StockChanged("SKU-1", 2));   // fails, retry scheduled
    await host.DeliverAsync(new StockChanged("SKU-1", 3));   // waits behind 2
    await host.DeliverAsync(new StockChanged("SKU-2", 1));   // not blocked

    log.For("SKU-1").Should().Equal(1);
    log.For("SKU-2").Should().Equal(1);

    host.Time.Advance(TimeSpan.FromSeconds(5));               // retry fires
    await host.ExecuteAndWaitAsync(() => ValueTask.CompletedTask);

    log.For("SKU-1").Should().Equal(1, 2, 3);
}
```

Rebalancing, fencing and parking are covered by the framework's deterministic simulation tests and by the transport conformance kit ("ordering per key under key-parallel consumption"), so you do not need to re-test them per service. See [testing strategy](/design/testing-strategy).

## Related

- [Routing and route options](/guide/messaging/routing)
- [Local queues](/guide/messaging/local-queues)
- [Error handling](/guide/handlers/error-handling)
- [Quarantine](/guide/durability/quarantine)
- [Consumer host design](/design/consumer-host)
- [Admission and fairness](/guide/hyperscale/admission)
