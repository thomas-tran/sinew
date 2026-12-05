# Batching

A batch handler receives many messages of one type in a single call, and the framework commits their effects and their dedupe records in one transaction. Use it when per-message overhead dominates: upserting price changes into a search index, writing clickstream to a warehouse, or applying stock changes in bulk. One round trip for 500 messages costs far less than 500 round trips.

## Quick start

```csharp
[Message("pricing.price-changed", Version = 1)]
[Topic("pricing.{Region}.{Category}")]
public sealed record PriceChanged(string Sku, string Region, string Category, decimal Price) : IIntegrationEvent;

[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]     // upsert by SKU; no inbox rows needed
public sealed class IndexPriceChanges(ISearchIndex index) : IBatchHandler<PriceChanged>
{
    public ValueTask HandleAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct) =>
        index.UpsertPricesAsync(batch, ct);
}
```

The consumer collects `PriceChanged` messages until it has 1,000 or 50 ms have passed since the first one arrived, whichever comes first, then calls the handler once.

## How it works

1. The consumer host receives messages for the handler's subscription and adds them to a pending batch for that handler.
2. The batch is released when it reaches `MaxSize`, or when `MaxWaitMilliseconds` has passed since its first message.
3. Duplicates are removed (see [Dedupe for batches](#dedupe-for-batches)).
4. The pipeline runs once for the batch: access is checked once, a single DI scope and unit of work are created, and the handler is called with the batch.
5. On success, the handler's writes and the batch's dedupe write commit in one transaction. Then every message in the batch is settled with the broker (for Kafka, the offset watermark is advanced).

Batch handlers work on `IIntegrationEvent` messages received from a transport, and on events delivered through a [local queue](/guide/messaging/local-queues). They do not run inline inside `PublishAsync`; an `IBatchHandler<T>` for a local `IEvent` without a local queue is a build error.

A batch handler is an independent consumer like any other event handler, so the same event can have a batch handler (search indexing) and ordinary handlers (cache invalidation) side by side. See [events](/guide/handlers/events#handler-isolation).

## Options

| Option | Default | Meaning |
|---|---|---|
| `MaxSize` | 100 | Most messages per batch |
| `MaxWaitMilliseconds` | 50 | Longest wait after the first message before releasing a partial batch |
| `[Dedupe(...)]` | `Dedupe:Default` from configuration | Duplicate-handling strategy for the batch |
| `[Timeout(Seconds = ...)]` | `Consumers:DefaultTimeout` | Applies to the whole batch call |

A batch is never larger than `MaxSize`, and never mixes tenants: each tenant's messages are batched separately, because each tenant may have its own database and unit of work.

## Sizing batches

Bigger batches mean fewer round trips but longer transactions, more memory and more work lost on failure. Start from the limits below, then measure.

### Store transaction limits

The batch's writes and its dedupe records share one transaction, so the store's limits cap the batch:

| Store | Limit per transaction | Practical batch size |
|---|---|---|
| PostgreSQL, SQL Server | No hard limit; lock duration and log size grow | 100–1,000 |
| Cosmos DB | 100 operations and 2 MB per transactional batch, one logical partition | Below 100 minus the dedupe writes; one partition key per batch |
| DynamoDB | 100 items and 4 MB per `TransactWriteItems` | Below 100 minus the dedupe items |

On Cosmos DB and DynamoDB, an inbox strategy writes one dedupe record per message, which halves the usable batch. Prefer `HandlerIsIdempotent` or `OffsetCheckpoint` there. If a batch cannot fit its effects and dedupe records in one transaction, startup reports the route, and the handler must be idempotent.

### Transport limits

The whole batch must finish within the transport's lock or poll limit, or messages are redelivered:

| Transport | Limit |
|---|---|
| Azure Service Bus | Peek-lock up to 5 minutes (renewed by the adapter) |
| Kafka consumer groups | `max.poll.interval.ms`, 5 minutes by default |
| Kafka share groups | Record lock 30 seconds by default, renewable |
| RabbitMQ | `consumer_timeout`, 30 minutes by default (enforced on quorum queues from 4.3) |

The adapter renews leases where it can, but a batch that takes minutes is a design problem: reduce `MaxSize`.

### Latency

`MaxWaitMilliseconds` adds up to that much delay at low traffic, when batches fill slowly. At high traffic batches fill before the wait ends, so the setting matters little. For search indexing, 50–200 ms is invisible to shoppers. For anything a user is waiting on, keep it small or do not batch.

### Concurrency

Each listener runs up to `Consumers:MaxConcurrency` batches at once, across partitions or keys. Total memory is roughly `MaxConcurrency × MaxSize × message size`. 32 concurrent batches of 1,000 messages of 1 KB is about 32 MB, which is fine; the same with 100 KB messages is not.

### Performance targets

The batch path commits one transaction per batch with a bulk dedupe write: a table-valued parameter on SQL Server, `COPY` on PostgreSQL, or a single offset-checkpoint row. Design target: ≥ 50,000 messages per second per instance for a simple handler on Kafka with offset checkpoints and batches of 500 (T3). These are targets to validate, not measurements.

## Dedupe for batches

| Strategy | What happens to a batch |
|---|---|
| `Inbox` | Before calling the handler, the framework bulk-checks the inbox and removes messages already processed. After the handler, it bulk-inserts the remaining IDs in the same transaction |
| `OffsetCheckpoint` | The batch's offsets are added to the partition's checkpoint (watermark plus completed set) in one row write. On restart, completed offsets are skipped |
| `HandlerIsIdempotent` | No record. The handler's writes must be safe to repeat, such as an upsert keyed by SKU with a version check |
| `[Dedupe(Key = nameof(X.EventId))]` | Like `Inbox`, but keyed on a business identifier |

Duplicates inside one batch (the same message ID twice, after a redelivery) are removed before the handler sees the batch, whatever the strategy.

`HandlerIsIdempotent` is the cheapest option and the right one for projections and indexes, but only if it is true. An upsert that compares versions is idempotent; an insert of a "price history" row is not. ADR-003 notes that the analyzer flags `HandlerIsIdempotent` on handlers that insert rows.

```csharp
// Idempotent: last writer wins by version, so replays and duplicates are harmless
public async ValueTask UpsertPricesAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct)
{
    var docs = new List<PriceDocument>(batch.Length);
    foreach (var p in batch.Span)
        docs.Add(new PriceDocument(p.Sku, p.Region, p.Price));
    await client.BulkUpsertAsync(docs, ct);
}
```

## Partial failure

When the handler throws, the whole batch's transaction rolls back, including its dedupe records, and no message is settled. The framework then has to work out whether one bad message or a systemic problem caused the failure.

1. **Retry the batch** according to the error policy, as for a single message. A database blip or a search cluster restart clears this way.
2. **Split when retries are exhausted.** The framework halves the batch and runs each half as its own batch, recursively. Halves that succeed commit and settle.
3. **Isolate the poison message.** When a batch of one still fails after its retries, that message goes through the normal exhausted path: quarantine (and `PublishFault()` if configured), or the poison policy on ordered routes.

So one malformed `PriceChanged` in a batch of 1,000 costs roughly ten extra handler calls (log₂ 1,000), and the other 999 are indexed.

```csharp
o.Errors.For<PriceChanged>()
    .On<SearchUnavailableException>().ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(2)).WithJitter())
    .OnExhausted().PublishFault();
```

::: warning
Splitting re-runs the handler for messages that were already part of a failed call. That is safe because the failed call rolled back. It is not safe if the handler made a side effect outside the transaction, such as calling an external API per message. Either make those calls idempotent (pass a key derived from each message ID) or do not batch them.
:::

If your handler can tell which items are bad without failing the whole call, validate them first. Messages that fail [validation](/guide/handlers/validation) are quarantined individually before the batch is formed, so they never reach the handler.

## Ordering

Batching and ordering work together, with three rules:

1. **Within a batch, messages for the same key are in order.** If a batch contains three `StockChanged` messages for `SKU-123`, they appear in the order they were published. Process the span in order, or reduce to the last value per key when only the latest matters.
2. **A parked key is excluded from batches.** If a message for `SKU-123` is waiting for a retry, later messages for that key are held back and not put into new batches. Other keys keep flowing.
3. **Splitting preserves order.** Halves keep the original order, and a later half that contains the same key as a failed earlier half waits until the earlier message succeeds or is released by the poison policy.

```csharp
[Message("inventory.stock-changed", Version = 1)]
public sealed record StockChanged([property: OrderingKey] string Sku, int Available) : IIntegrationEvent;

[Batch(MaxSize = 500, MaxWaitMilliseconds = 100)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]
public sealed class ProjectStockLevels(StorefrontReadDb db) : IBatchHandler<StockChanged>
{
    public async ValueTask HandleAsync(ReadOnlyMemory<StockChanged> batch, CancellationToken ct)
    {
        // Per-key order is preserved, so the last message per SKU is the current level
        var latest = new Dictionary<string, int>();
        foreach (var change in batch.Span)
            latest[change.Sku] = change.Available;

        await db.UpsertStockLevelsAsync(latest, ct);
    }
}
```

With key-parallel consumers on Kafka, batches can be formed across many keys in one partition, and the offset checkpoint advances only up to the lowest unfinished offset. See [partitioning](/guide/messaging/partitioning).

## Limits

- Batch handlers take events only (`IBatchHandler<TEvent> where TEvent : IEvent`). Commands have exactly one handler and a result per message.
- A batch is one transaction, so it is bounded by the store's transaction limits and the transport's lock limits listed above.
- Batch handlers cannot be used inline with `PublishAsync`; they need a transport or a local queue.
- `IMessageContext` in a batch handler describes the batch's first message. Per-message metadata is not available in the handler.

## Testing

Unit-test the handler by passing an array; `ReadOnlyMemory<T>` converts implicitly:

```csharp
[Fact]
public async Task Keeps_the_last_level_per_sku()
{
    var db = new FakeStorefrontReadDb();
    var handler = new ProjectStockLevels(db);

    await handler.HandleAsync(new[]
    {
        new StockChanged("SKU-1", 10),
        new StockChanged("SKU-2", 4),
        new StockChanged("SKU-1", 7),
    }, CancellationToken.None);

    db.Levels["SKU-1"].Should().Be(7);
}
```

With the test host, deliver several messages and let the in-memory transport form batches using the handler's `MaxSize` and `MaxWaitMilliseconds` on controlled time:

```csharp
[Fact]
public async Task One_bad_price_does_not_block_the_rest()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddSearchModule();
        s.AddSingleton<ISearchIndex>(new IndexThatRejects(sku: "BAD-SKU"));
    });

    await host.ExecuteAndWaitAsync(async () =>
    {
        foreach (var sku in new[] { "SKU-1", "BAD-SKU", "SKU-3" })
            await host.DeliverAsync(new PriceChanged(sku, "au", "kettles", 49.95m));
        host.Time.Advance(TimeSpan.FromMinutes(5));       // release the batch and run scheduled retries
    });

    host.Quarantined().Should().ContainSingle(q => q.MessageType == "pricing.price-changed");
}
```

## Related

- [Handlers](/guide/handlers/)
- [Events](/guide/handlers/events)
- [Error handling](/guide/handlers/error-handling)
- [Partitioning](/guide/messaging/partitioning)
- [Idempotency](/guide/durability/idempotency)
- [Stores](/guide/stores/)
