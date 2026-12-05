# Durable messaging

Durable messaging makes a message commit together with the business data that caused it, and then delivers it at least once with every effect applied once. Use it for anything another service must not miss: `OrderPlaced`, `AuthorizePayment`, `StockReserved`. Use local dispatch for in-process work and best-effort delivery for loss-tolerant signals such as `ProductViewed`.

This page covers the unit of work, the transactional outbox, the relay that moves messages to a broker, and the consumer-side duplicate handling (inbox). [Idempotency](/guide/durability/idempotency) covers the full end-to-end story, and [quarantine](/guide/durability/quarantine) covers what happens to messages that cannot be processed.

## Quick start

The Orders service places an order and announces it. Two attributes and one `PublishAsync` call are all the feature code needs.

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;

public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        // Staged in the outbox. Nothing is sent yet.
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);

        return new OrderReceipt(order.Id);
    }
}
```

The platform engineer chooses the store and the transport once:

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": { "events": { "Provider": "Kafka", "ConnectionStringName": "Kafka" } },
    "Routes": { "orders.*": "events" },
    "Relay": { "Mode": "Signal", "BatchSize": 100 },
    "Dedupe": { "Default": "Inbox", "RetentionDays": 7 }
  }
}
```

The Inventory service consumes the event with the same handler interface it would use for a local event:

```csharp
public sealed class ReserveStock(InventoryDb db, IUnitOfWork uow, IDispatcher dispatcher)
    : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        await using var savepoint = await uow.SavepointAsync(ct);

        foreach (var line in evt.Lines)
        {
            var updated = await db.Stock
                .Where(s => s.Sku == line.Sku && s.Available >= line.Quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Available, x => x.Available - line.Quantity), ct);

            if (updated == 0)
            {
                await savepoint.RollbackAsync(ct);
                await dispatcher.PublishAsync(new StockReservationFailed(evt.OrderId, line.Sku), ct);
                return;
            }
        }

        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

Neither handler calls `SaveChangesAsync` or talks to Kafka. The framework commits, relays and deduplicates.

## How it works

Three transactions, each local to one database, replace a distributed transaction:

1. **Producer commit.** The unit of work commits the order rows, the idempotency receipt, any saga state and the outbox row in one database transaction. See the [request transaction sequence](/diagrams/02a-request-transaction-sequence.html).
2. **Relay.** After commit, the relay reads committed outbox rows and produces them to the broker with their original message IDs.
3. **Consumer commit.** The consumer host checks the envelope, runs the handler, and commits the handler's writes and a duplicate-detection record in one transaction. Only then does it settle the message with the broker. See the [relay and consume sequence](/diagrams/02b-relay-consume-sequence.html).

A crash between any two steps causes a redelivery, never a loss, and the dedupe record turns the redelivery into a no-op. That is what "at-least-once delivery, effects deduplicated" means.

### Message lifecycle

Every durable message moves through the same states. The [message lifecycle diagram](/diagrams/04-message-lifecycle.html) shows them visually.

| State | Meaning | Leaves by |
|---|---|---|
| Staged | Outbox row written inside the business transaction | Commit, or disappears on rollback |
| Ready | Committed and due | Relay claims it, or CDC reads it |
| Claimed | Leased by one relay worker | Broker ack → Delivered; lease lost → Lease expired |
| Lease expired | Relay crashed or timed out | Reclaimed → Ready, same message ID |
| Delivered | Broker accepted it; consumer is processing | Commit or duplicate → Processed; transient failure → Retry scheduled; invalid → Quarantined |
| Retry scheduled | Waiting for `due_at` with backoff and jitter | Due → Ready; budget exhausted → Quarantined |
| Processed | Dedupe record written and broker settled | Terminal |
| Quarantined | Needs an operator | Terminal unless replayed |

## The unit of work

The unit of work is pipeline stage 8. It wraps the handler and does four things in order:

1. Reserves the idempotency receipt, when the command is `[Idempotent]`.
2. Opens (or joins) the store transaction and runs the handler and its before and after hooks inside it.
3. Saves pending changes. With EF Core this is one `SaveChangesAsync` on the handler's `DbContext`.
4. Commits business rows, receipt, saga state, outbox rows and the consumer's dedupe record together.

What this means for your code:

- **Do not call `SaveChangesAsync` or commit in a handler.** The stage does both after the handler returns. An early `SaveChangesAsync` inside the open transaction is redundant; committing a transaction yourself splits your writes from the outbox row.
- **Messages you publish or send are staged, not sent.** If the handler throws, the transaction rolls back and the staged messages disappear with the order.
- **Nested dispatch joins the outer unit of work.** A command handler that calls `SendAsync` on another local transactional command runs both in one transaction.
- **Use savepoints for partial rollback.** `IUnitOfWork.SavepointAsync` creates a savepoint where the store supports one (PostgreSQL, SQL Server, EF Core over either). Rolling back to it undoes database writes and discards messages staged after it, while keeping earlier work and the dedupe record. Cosmos DB and DynamoDB have no savepoints; see their store pages.
- **After hooks run inside the transaction, after-commit hooks run after it.** Write an audit row in an `IAfterHandler<,>`. Push a SignalR notification in an `IAfterCommit<,>`. Analyzer SNW0403 rejects an after-commit hook that writes through the unit of work, because that transaction has already committed.

Which store backs the transaction, and how far it reaches, depends on the store: a database transaction on PostgreSQL and SQL Server, a transactional batch in one logical partition on Cosmos DB, `TransactWriteItems` on DynamoDB. See the [store matrix](/guide/stores/).

## The outbox

An outbox row is the message, its envelope and its routing decision, written in your transaction.

- **The message ID is assigned at staging** (UUIDv7, `Guid.CreateVersion7()`), and never regenerated. Every resend by the relay carries the same ID, which is what lets consumers deduplicate.
- **The payload is serialized once** and stored as bytes. The relay sends those bytes unchanged, and the consumer hashes them to detect a reused ID with different content (`IdConflict`).
- **Routing is resolved at staging.** The transport name, the resolved topic (for `[Topic]` templates and `PublishToTopicAsync`) and the ordering key are stored on the row, so a configuration change after commit does not reroute messages already staged.
- **Scheduled messages are outbox rows with a due time.** `ScheduleAsync` and `CancelScheduledAsync` therefore commit atomically with business data in the store that holds the scheduled row. Across services, cancel from a consumer in the owning service, and make the scheduled handler check current state when it runs. See [scheduling](/guide/messaging/scheduling).
- **Retries live in the outbox too.** `ThenSchedule(...)` releases the message and writes it back with a later `due_at`, in time buckets, so a retry storm does not hammer the broker.
- **Large payloads** above the transport's limit are moved to blob storage before the row is written. See [claim check](/guide/durability/claim-check).

`[Delivery(DeliveryMode.BestEffort)]` skips the outbox. The message is sent directly after the call, at most once, and is lost if the process or broker fails at the wrong moment. Use it only for signals you can afford to lose.

| Delivery mode | Guarantee | Typical latency | E-commerce use |
|---|---|---|---|
| Local | In-process call | Nanoseconds | `GetProduct`, `PlaceOrder` |
| Durable (default for integration events and remote commands) | At-least-once delivery; effects deduplicated | Milliseconds | `OrderPlaced`, `AuthorizePayment` |
| BestEffort | At-most-once, no outbox | Sub-millisecond | `ProductViewed` |

## Transactional and non-transactional routes

`[Transactional]` on a command puts its handler inside the unit of work. Consumer handlers (an `IEventHandler<OrderPlaced>` fed by a transport, a saga handler) always run in one, because their dedupe record must commit with their effects.

| Route | Business writes and outbox | What can go wrong |
|---|---|---|
| `[Transactional]` command, consumer handler, saga | One transaction | Nothing is half-done: both commit or neither does |
| Non-transactional command that publishes an integration event | Each `PublishAsync` commits its outbox row in its own short transaction, immediately | The event can commit while your later business write fails, or your earlier write can commit while the event's transaction fails |
| Background job, hosted service | Same as non-transactional, unless the job dispatches a `[Transactional]` command | Same |

A message published from a non-transactional route is still durable: once `PublishAsync` returns, it will be delivered. It is just not atomic with your other writes. Analyzer **SNW0202** (Info) reports every integration event published from a route that is not transactional, and its code fix adds `[Transactional]`. Leave the finding in place only when the publish is the route's only write.

Platform teams can make every command transactional without the attribute:

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Orders");
    o.UnitOfWork.TransactionalCommandsByDefault = true;   // default: false
});
```

Queries are never transactional. A query that publishes an integration event is almost always a design mistake, and SNW0202 flags it.

## Relay modes

The relay moves committed outbox rows to the transport. It runs inside your service by default, as a hosted background worker. Two modes exist, chosen per service in configuration.

### Signal and sweeper (T1 and T2)

1. After a commit that staged messages, the unit of work signals the relay in the same process.
2. The relay claims a batch of Ready rows with a lease and a fencing token, using `FOR UPDATE SKIP LOCKED` on PostgreSQL and `UPDLOCK, READPAST, ROWLOCK` on SQL Server.
3. It sends the batch with the transport's batch API (`ServiceBusMessageBatch`, Kafka producer batching, RabbitMQ batched publisher confirms).
4. It marks the rows sent. The mark carries the fencing token, so a worker that lost its lease cannot overwrite a newer claim.
5. The sweeper runs every `SweepInterval` on every instance. It picks up rows whose lease expired (a relay crashed after claiming) and rows committed by an instance that died before signalling.

The cost is four writes per message on the source database: insert, claim, mark and cleanup. Latency is milliseconds when healthy (design target: p99 producer commit to consumer commit ≤ 250 ms at T2).

To scale out, shard the outbox. Rows are assigned to a shard by a hash of their ordering key, each shard has exactly one lease, and relays on different instances own different shards. Per-key order holds because one key always lands in one shard.

### CDC (T3 and T4)

The relay tails the database's change log instead of polling the table. The only write on the hot database is the insert. Rows are cleaned up by dropping whole time partitions rather than by deleting rows.

| Store | Change source | Latency when healthy |
|---|---|---|
| PostgreSQL | Logical decoding (one replication slot per database) | Typically sub-second |
| Cosmos DB | Change feed | Near real-time, but the processor waits when idle: tune `PollDelay` (the SDK default is 5 s) |
| SQL Server | SQL Server CDC | Capture polls every 5 s by default |
| Azure SQL Database | SQL Server CDC on a fixed schedule | About 20 s, with no SLA |
| DynamoDB | DynamoDB Streams | Near real-time; stream records are kept 24 hours |

If your service is on SQL Server and needs sub-second delivery at T3, keep partitioned signal relays instead of switching to CDC. [CDC relay](/guide/hyperscale/cdc-relay) covers operations, and the store pages cover enabling CDC on each managed offering.

```json
{
  "Sinew": {
    "Relay": {
      "Mode": "Cdc",
      "BatchSize": 500,
      "Cdc": { "PollDelay": "00:00:00.250" }
    }
  }
}
```

### Relay options

| Key (`Sinew:Relay:*`) | Default | Meaning |
|---|---|---|
| `Mode` | `Signal` | `Signal` or `Cdc` |
| `BatchSize` | `100` | Rows claimed or read per batch |
| `Shards` | `1` | Outbox shards; each has one lease (signal mode) |
| `LeaseDuration` | `00:00:30` | How long a claim is valid before the sweeper may reclaim it |
| `SweepInterval` | `00:00:05` | How often the sweeper looks for expired leases and unsignalled rows |
| `MaxBackoff` | `00:01:00` | Upper bound of the relay's backoff while the broker is unavailable |
| `Cdc:PollDelay` | `00:00:01` | Idle wait between change-log reads (CDC mode) |

The same options exist in code through `o.Relay(r => { r.Mode = RelayMode.Cdc; r.BatchSize = 500; })`. The [relay design](/design/relay) describes leases, fencing and checkpointing in detail.

## Inbox and duplicate handling

Every consumer handler gets a duplicate-detection record that commits in the same transaction as its effects. Three strategies exist, chosen per handler. The default comes from the scale tier.

| Strategy | How it works | Cost | Use for |
|---|---|---|---|
| `Inbox` | Inserts (tenant, consumer, message ID) in the handler's transaction; a duplicate insert means "already processed" | One row per message | The default on any transport |
| `OffsetCheckpoint` | Stores, per partition, the contiguous watermark plus a compact set of completed offsets above it, in the handler's transaction | One row per partition per transaction | Kafka consumer groups and Event Hubs at T3–T4 |
| `HandlerIsIdempotent` | No record; the handler's write is naturally idempotent | None | Projections, search indexing, upserts with a version |

```csharp
// Default: inbox. Nothing to write.
public sealed class ReserveStock(...) : IEventHandler<OrderPlaced> { /* ... */ }

// High-volume Kafka consumer in Inventory at T3
[Dedupe(DedupeStrategy.OffsetCheckpoint)]
public sealed class ApplyStockChanges(InventoryDb db) : IEventHandler<StockChanged> { /* ... */ }

// Upsert by SKU and version: replaying the same message changes nothing
[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]
public sealed class IndexPriceChanges(ISearchIndex index) : IBatchHandler<PriceChanged>
{
    public ValueTask HandleAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct) =>
        index.UpsertPricesAsync(batch, ct);
}
```

Points to know:

- **Each handler of an event is its own consumer.** If both `ReserveStock` and the checkout saga handle `OrderPlaced`, each has its own dedupe record, retries and quarantine entry. A failing handler never re-runs the other.
- **Offset checkpoints need one consumer per partition.** Kafka share groups and competing-consumer queues use the inbox. Startup rejects `OffsetCheckpoint` on a route that cannot support it.
- **Business-key dedupe** keys the inbox on a property instead of the message ID, for producers that do not reuse IDs on retry, such as payment-provider webhooks: `[Dedupe(Key = nameof(PaymentWebhook.EventId))]`.
- **Retention** (`Dedupe:RetentionDays`, default 7) must outlive the broker's redelivery and replay horizon. The host checks this at startup. See [idempotency](/guide/durability/idempotency#retention-and-the-startup-check).
- **Declaring `HandlerIsIdempotent` wrongly causes duplicate effects.** The analyzer flags it on handlers that insert rows.

Batch handlers write one bulk dedupe record per batch: a table-valued parameter on SQL Server, `COPY` on PostgreSQL, or one offset checkpoint.

## Options

| Key | Default | Meaning |
|---|---|---|
| `Sinew:Store:Provider` | none (required for durable routes) | `SqlServer`, `PostgreSql`, `EntityFrameworkCore`, `CosmosDb`, `DynamoDb`, `MongoDb`, `Sqlite`, `InMemory` |
| `Sinew:Relay:*` | see [relay options](#relay-options) | Relay mode and tuning |
| `Sinew:Dedupe:Default` | `Inbox` at T1–T2; `OffsetCheckpoint` for ordered-log routes at T3–T4 | Default consumer strategy |
| `Sinew:Dedupe:RetentionDays` | `7` | How long inbox rows and completed-offset sets are kept |
| `Sinew:Idempotency:DefaultWindow` | `24:00:00` | API idempotency receipt lifetime |
| `Sinew:UnitOfWork:TransactionalCommandsByDefault` | `false` | Treat every command as `[Transactional]` |

The full list is in the [configuration reference](/reference/configuration).

## Failure behaviour

| Failure | What happens | Who acts | You see |
|---|---|---|---|
| Handler throws before commit | Order and outbox row roll back together | Caller retries with the same `Idempotency-Key` | Error response; no order |
| Database unavailable | Command fails; nothing is staged | Caller | Error rate |
| Broker unavailable | Rows stay Ready; relay backs off up to `MaxBackoff` | SRE | Oldest outbox age alert |
| Relay crashes after send, before mark | Lease expires; sweeper resends with the same ID; consumer drops the duplicate | Framework | Duplicate metric |
| Two relays think they own a shard | The stale one fails the fencing check on mark; its work is discarded | Framework | Lease-lost metric |
| Consumer crashes before commit | Broker redelivers; transaction runs again | Framework | Retry metric |
| Consumer crashes after commit, before settle | Redelivered; dedupe record found; settled as a duplicate | Framework | Duplicate metric |
| Lease or lock lost mid-handler | Handler is cancelled; message redelivered | Framework | Lease-lost metric |
| Same message ID, different payload | Quarantined as `IdConflict`; never applied | Operator | Quarantine reason |
| Retries exhausted | Quarantined with the last error | Operator | Quarantine count alert |
| CDC change log falls behind | Delivery is delayed, nothing is lost; on PostgreSQL the slot retains WAL and disk grows | SRE | Relay lag, slot lag |
| Handler writes to a second database or calls an API outside the transaction | Those effects can repeat on redelivery | Feature team | "Stock reserved twice" in the runbook |

The last row is the one the framework cannot prevent. Keep every effect inside the unit of work, or make it idempotent with a downstream key: see [downstream calls](/guide/durability/idempotency#layer-5-downstream-calls).

## Testing

The test host runs the real pipeline, including the unit of work, against the in-memory store and transport.

```csharp
[Fact]
public async Task Placing_an_order_stages_OrderPlaced_atomically()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

    host.Published<OrderPlaced>().Should().ContainSingle(e => e.OrderId == receipt.OrderId);
}

[Fact]
public async Task A_failing_handler_publishes_nothing()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

    var act = () => host.SendAsync(new PlaceOrder(emptyCartId, shipTo), caller: TestCaller.User(customerId)).AsTask();

    await act.Should().ThrowAsync<CartEmptyException>();
    host.Published<OrderPlaced>().Should().BeEmpty();   // rolled back with the order
}
```

`host.ExecuteAndWaitAsync(...)` waits until every message caused by the action has been relayed and handled, which is the easiest way to test a full `PlaceOrder` → `OrderPlaced` → `ReserveStock` flow in one process. Redelivery and duplicate tests are on the [idempotency page](/guide/durability/idempotency#testing). Store adapters additionally pass the conformance kit, which kills relays and consumers at every step listed in the failure table.

## Related

- [Idempotency, end to end](/guide/durability/idempotency)
- [Quarantine](/guide/durability/quarantine)
- [Choosing a message store](/guide/stores/)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Relay design](/design/relay)
- [Consumer host design](/design/consumer-host)
