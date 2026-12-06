# Batching

::: tip Built for messaging
Batch subscriptions for integration messages are built: see [Batch processing](/guide/messaging/batch-processing). The rest of this page describes local handler batching, which is not.
:::

::: warning Planned, not yet available
Batch handling does not exist in the code. `IBatchHandler<T>`, `[Batch]` and `[Dedupe]` are not defined anywhere in `src`, and there is no consumer host to collect messages. This page records the intended design so that it can be reviewed. Every code block is fenced as `text` because none of it compiles today.
:::

A batch handler would receive many messages of one type in a single call and commit their effects and their dedupe records in one transaction. The case for it is per-message overhead: upserting price changes into a search index, writing clickstream to a warehouse, or applying stock changes in bulk. One round trip for 500 messages costs far less than 500 round trips.

## What exists today

Handlers take one message at a time: `ICommandHandler<,>`, `IQueryHandler<,>`, `IStreamQueryHandler<,>` and `IEventHandler<>`. To apply many changes in one call today, send one command that carries the list:

- a command such as `ApplyPriceChanges(IReadOnlyList<PriceChange> Changes)` with one handler that does the bulk write;
- a validator on that command that limits the list size.

This is an ordinary command. It has no timed collection of messages, no dedupe and no partial-failure handling. See [handlers](/guide/handlers/).

## Intended design

```text
[Message("pricing.price-changed", Version = 1)]
[Topic("pricing.{Region}.{Category}")]
public sealed record PriceChanged(string Sku, string Region, string Category, decimal Price) : IIntegrationEvent;

[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]
public sealed class IndexPriceChanges(ISearchIndex index) : IBatchHandler<PriceChanged>
{
    public ValueTask HandleAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct) =>
        index.UpsertPricesAsync(batch, ct);
}
```

The consumer would collect `PriceChanged` messages until it has 1,000 or 50 ms have passed since the first one arrived, then call the handler once. The pipeline would run once per batch: access checked once, one DI scope and one unit of work. On success the handler's writes and the batch's dedupe write would commit together, then every message in the batch would be settled with the broker.

| Option | Intended default | Meaning |
|---|---|---|
| `MaxSize` | 100 | Most messages per batch |
| `MaxWaitMilliseconds` | 50 | Longest wait after the first message before releasing a partial batch |
| `[Dedupe(...)]` | From configuration | Duplicate-handling strategy |
| `[Timeout(Seconds = ...)]` | From configuration | Applies to the whole batch call |

Open questions that the design does not settle:

- How partial failure inside a batch is reported, and whether a failing batch is split and retried.
- Which dedupe strategies a batch can use on stores with small transaction limits (Cosmos DB and DynamoDB cap a transaction at 100 operations).
- How batches interact with ordered routes and with multiple tenants.
- The performance targets. None has been measured.

Batching depends on the consumer host, the outbox and inbox, and error policies, none of which are built. See [events](/guide/handlers/events#planned-not-yet-available) and [error handling](/guide/handlers/error-handling#planned-not-yet-available).

## Related

- [Handlers](/guide/handlers/)
- [Events](/guide/handlers/events)
- [Error handling](/guide/handlers/error-handling)
- [Durability and the outbox](/guide/durability/)
