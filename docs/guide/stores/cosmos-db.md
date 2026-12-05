# Cosmos DB store

The Cosmos DB store (NoSQL API) keeps outbox, inbox, receipt and saga documents in **your** container, next to your business documents, and commits them with a transactional batch in one logical partition. A change feed relay delivers outbox documents to the broker. It is in GA scope (delivery stage 5).

In the e-commerce scenario, Cart and Shipping use it. The single most important decision is the partition key, because a transaction can never cross it.

## Quick start

Reference `Sinew.Store.CosmosDb`.

```csharp
builder.Services.AddSinew(o =>
{
    o.UseCosmosDb(connectionStringName: "Shipping", cosmos =>
    {
        cosmos.Database = "shipping";
        cosmos.Container = "shipments";                 // your business container
        cosmos.LeaseContainer = "sinew-leases"; // change feed leases
    });
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("shipping.*").To("events");
});
```

```json
{
  "ConnectionStrings": { "Shipping": "AccountEndpoint=https://shop-shipping.documents.azure.com:443/" },
  "Sinew": {
    "Store": { "Provider": "CosmosDb", "ConnectionStringName": "Shipping" },
    "Relay": { "Mode": "Cdc", "Cdc": { "PollDelay": "00:00:00.500" } }
  }
}
```

A connection string with only `AccountEndpoint` uses the workload's managed identity (`DefaultAzureCredential`) with a Cosmos DB data-plane role.

A handler writes through the batch the unit of work holds for one partition:

```csharp
public sealed class CreateShipment(ICosmosUnitOfWork uow, IMessageContext message)
    : IEventHandler<OrderConfirmed>
{
    public ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct)
    {
        var partition = new PartitionKeyBuilder()
            .Add(message.Tenant)
            .Add(evt.OrderId.ToString())
            .Build();

        uow.BatchFor(partition).CreateItem(new ShipmentDocument
        {
            Id = $"shipment:{evt.OrderId}",
            TenantId = message.Tenant!,
            OrderId = evt.OrderId,
            Status = ShipmentStatus.AwaitingPickup,
        });

        return ValueTask.CompletedTask;
    }
}
```

After the handler returns, the framework adds the inbox document for this `OrderConfirmed` to the same batch and executes it. The shipment and the dedupe record commit together or not at all.

## How it works

`ICosmosUnitOfWork.BatchFor(partitionKey)` returns the SDK's `TransactionalBatch` for that logical partition. Use it like any transactional batch: `CreateItem`, `UpsertItem`, `ReplaceItem` (with `IfMatchEtag` for optimistic concurrency), `PatchItem`, `DeleteItem`.

At commit, the framework appends its own operations to the same batch:

- one idempotency receipt document, for an `[Idempotent]` command;
- one inbox document, for a consumer using the inbox strategy;
- one outbox document per message published, sent or scheduled;
- the saga state document, for a saga.

Then it calls `ExecuteAsync` and checks the response. If the handler wrote nothing, the framework's documents go to the tenant's framework partition (`[tenant, "_sinew"]`).

Reads do not go through the batch. Read with the `Container` as usual; reads see committed data only.

## Partition key design

**Rule: everything one unit of work writes must share one logical partition key.** That includes the framework's receipt, inbox and outbox documents, which follow the batch's key automatically. So design the key around the unit of work, not around query patterns alone.

Use a **hierarchical partition key** with the tenant first:

| Service | Hierarchical key | Why |
|---|---|---|
| Cart | `/tenantId`, `/customerId` | One customer's cart, its receipts and its scheduled `SendCartReminder` co-locate |
| Shipping | `/tenantId`, `/orderId` | The shipment, its inbox records and its `OrderShipped` outbox document co-locate |
| Orders (if it ran on Cosmos DB) | `/tenantId`, `/customerId` | The order, its idempotency receipt (keyed by caller) and its `OrderPlaced` outbox document co-locate |

Tenant first means tenant-scoped queries and per-tenant operations (export, offboarding) target a prefix of the key instead of fanning out. It also keeps one large seller from sharing logical partitions with others. A logical partition holds at most 20 GB, so the second level must split each tenant's data finely enough; a customer or order ID does.

Per-key ordering also follows from this design. The change feed is ordered within a logical partition, so when the ordering key (`OrderId`) is part of the partition key, the relay sees a key's messages in commit order.

```json
{
  "id": "shipments",
  "partitionKey": { "paths": [ "/tenantId", "/orderId" ], "kind": "MultiHash", "version": 2 },
  "defaultTtl": -1,
  "indexingPolicy": {
    "includedPaths": [ { "path": "/*" } ],
    "excludedPaths": [ { "path": "/payload/?" }, { "path": "/headers/*" }, { "path": "/\"_etag\"/?" } ]
  }
}
```

`defaultTtl: -1` enables per-item TTL without expiring business documents. Excluding framework payloads from indexing keeps write RU charges down.

### A second example: atomic scheduling in Cart

`AddToCart` is a `[Transactional]` command, so it runs in the unit of work and its scheduled reminder joins the batch.

```csharp
public sealed class AddToCartHandler(ICosmosUnitOfWork uow, Container carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<AddToCart>
{
    public async ValueTask HandleAsync(AddToCart cmd, CancellationToken ct)
    {
        var partition = new PartitionKeyBuilder().Add(caller.Tenant).Add(caller.UserId).Build();
        var cart = await carts.ReadItemAsync<CartDocument>($"cart:{caller.UserId}", partition, cancellationToken: ct);

        var updated = cart.Resource.Add(cmd.Sku, cmd.Quantity);
        if (updated.ReminderId is { } previous)
            await dispatcher.CancelScheduledAsync(previous, ct);
        updated.ReminderId = await dispatcher.ScheduleAsync(new SendCartReminder(updated.CartId), TimeSpan.FromHours(1), ct);

        uow.BatchFor(partition).ReplaceItem(updated.Id, updated,
            new TransactionalBatchItemRequestOptions { IfMatchEtag = cart.ETag });
    }
}
```

The cart update, the cancellation of the old reminder and the new scheduled reminder commit in one batch. A concurrent change to the cart fails the `IfMatchEtag` check, the whole batch fails, and the command is retried.

## Transactional batch limits

| Limit | Value | What it means for you |
|---|---|---|
| Operations per batch | 100 | Your operations plus framework documents (one receipt or inbox document, one per staged message, saga state) |
| Batch size | 2 MB | Total of all documents in the batch |
| Partition scope | One logical partition of one container | A second `BatchFor` with a different key throws |
| Cross-partition transactions | In preview | Not relied on |
| Savepoints | None | `IUnitOfWork.SavepointAsync` throws `NotSupportedException`; decide before adding operations |

The framework checks the operation count and estimated size before executing, and throws `StoreTransactionLimitException` naming the route, so you find out in tests rather than from a 413 in production. Payloads that would push one document over the item size limit go through [claim check](/guide/durability/claim-check).

**When a handler must write to several partitions** (for example, updating every cart that contains a recalled SKU), do not try to make it one transaction. Publish one message per partition and let each be its own unit of work. If you cannot, the handler must be idempotent and declare `[Dedupe(DedupeStrategy.HandlerIsIdempotent)]`, and startup lists it, because the dedupe record cannot commit with writes outside its partition.

## Duplicate handling

The inbox document has a deterministic ID, `inbox:{consumer}:{messageId}`, and is created with `CreateItem`. A redelivered message makes that operation fail with 409 Conflict, which fails the whole batch. The framework recognises the conflict on its own document, treats the message as a duplicate and settles it. Your writes never apply twice.

Offset checkpoints are not supported on the Cosmos DB store: a checkpoint row per Kafka partition cannot share a logical partition with every handler's writes. Kafka consumers on Cosmos DB use the inbox or an idempotent handler.

## Change feed relay

The relay uses the change feed processor (latest-version mode) on your container, filtered to outbox documents, with leases in `LeaseContainer`.

- **Signal mode is not available.** Cosmos DB has no efficient cross-partition claim, and the change feed already delivers inserts at low cost.
- **Poll delay.** The processor waits `PollDelay` between reads when a partition has no new changes. The SDK default is 5 s, which would add up to 5 s of latency to a quiet partition. Sinew defaults to 1 s; set 100–500 ms for checkout-path services, at the cost of more empty reads.
- **Scale-out.** Leases are per feed range, so relay work spreads across instances automatically as the container grows physical partitions.
- **Checkpoints** are written to the lease container only after the broker acknowledges the batch. A crash re-sends from the last checkpoint; consumers drop the duplicates.
- **Outbox documents are insert-only.** Latest-version mode delivers only the newest version of an item, which is safe precisely because outbox documents are never updated.
- **Start position.** On first start the processor reads from the time recorded when the store was installed, not from the beginning of the container.

```json
{
  "Sinew": {
    "Relay": {
      "Mode": "Cdc",
      "BatchSize": 200,
      "Cdc": { "PollDelay": "00:00:00.250" }
    }
  }
}
```

## Cleanup

Framework documents carry a `ttl`:

| Document | TTL |
|---|---|
| Outbox | 2 days (must exceed the longest relay outage you will tolerate) |
| Inbox | `Dedupe:RetentionDays` |
| Idempotency receipt | The route's idempotency window |
| Saga tombstone | Saga retention (`[Saga(Retention = ...)]`, 7 days by default) |
| Quarantine | `Quarantine:RetentionDays` |

TTL deletes run in the background using spare request units, so they can lag when the container is saturated; the framework ignores expired documents that still exist. Deletes do not appear in the latest-version change feed, so the relay never sees them.

## Request units

| Cost | Guidance |
|---|---|
| Writes | Each batch operation is charged as a normal write. A typical `PlaceOrder` batch is the order, one receipt and one outbox document |
| Indexing | Exclude `/payload/?` and `/headers/*` (above); framework documents are never queried by payload |
| Change feed | Reads charge the monitored container and the lease container; a lower `PollDelay` means more empty reads |
| TTL deletes | Use spare RUs; size provisioned throughput with some headroom |
| Hot partitions | A physical partition has a throughput ceiling. A flash sale on one tenant's partition prefix is still bounded by it, which is another reason the second key level must be fine-grained |

Autoscale throughput suits peak-sale traffic. Serverless works for low-volume services but caps throughput.

## Tenancy

- **Shared:** hierarchical key with the tenant first (`Isolation.PartitionKey`). The framework always includes the tenant in the key of its own documents.
- **Dedicated:** a large brand gets its own container or account through the tenant catalog. Each container has its own change feed and relay leases.
- **Access:** Cosmos DB data-plane role assignments can be scoped to a database or container, which suits dedicated tenants.

```csharp
o.Tenancy(t =>
{
    t.ResolveFrom(TenantSource.Claim("tid"));
    t.Catalog<SqlTenantCatalog>();
    t.Default(TenancyModel.Shared, Isolation.PartitionKey);
});
```

See [multi-tenancy](/guide/multi-tenancy).

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Batch fails (409 on your document, 412 etag mismatch, throttling 429) | Nothing commits; the message is retried by the route's error policy. 429s use the SDK's retry-after |
| Batch fails with 409 on the framework's inbox document | Duplicate; settled without effects |
| Batch over 100 operations or 2 MB | `StoreTransactionLimitException` before execution; message quarantined after retries if it never fits |
| Second partition key in one unit of work | `InvalidOperationException` naming the route |
| Relay down | Outbox documents wait; delivered on restart as long as their TTL has not expired. Alert on change feed lag well before 2 days |
| Region failover (multi-region account) | The change feed continues in the new write region; duplicates are possible and dropped by consumers |

## Testing

Use the Cosmos DB emulator or a dedicated test account for integration tests. Check that your emulator version supports hierarchical partition keys and the change feed processor before relying on it in CI. The store conformance kit includes a batch-limit test and a cross-tenant leakage test.

```csharp
[Fact]
public async Task Shipment_and_inbox_commit_in_one_batch()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddShippingModule();
        s.ConfigureSinew(o => o.UseCosmosDb(connectionString: cosmos.ConnectionString));
    }, tenants: ["seller-42"]);

    var evt = new OrderConfirmed(orderId);
    var id = Guid.CreateVersion7();
    await host.DeliverAsync(evt, messageId: id, tenant: "seller-42");
    await host.DeliverAsync(evt, messageId: id, tenant: "seller-42");   // duplicate: 409 on inbox

    (await CountShipments(host, "seller-42", orderId)).Should().Be(1);
}
```

## Related

- [Message stores](/guide/stores/)
- [DynamoDB](/guide/stores/dynamodb)
- [Multi-tenancy](/guide/multi-tenancy)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Azure](/guide/cloud/azure)
- [Message store schema](/design/message-store-schema)
