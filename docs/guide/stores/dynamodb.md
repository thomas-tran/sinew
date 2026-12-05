# DynamoDB store

The DynamoDB store writes outbox, inbox, receipt and saga items in the same `TransactWriteItems` call as your business items, and relays outbox items to the broker from DynamoDB Streams. It is in GA scope (delivery stage 5) and suits AWS services that already keep their data in DynamoDB.

In the e-commerce examples below, a Loyalty service on DynamoDB records pending points when an order is placed.

## Quick start

Reference `Sinew.Store.DynamoDb`. The framework keeps its items in its own tables, with a common prefix, in the same account and region as your business tables.

```csharp
builder.Services.AddSinew(o =>
{
    o.UseDynamoDb(dynamo =>
    {
        dynamo.TablePrefix = "loyalty-sinew-";   // -outbox, -inbox, -receipts, -sagas, -quarantine, -leases
    });
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("loyalty.*").To("events");
});
```

```json
{
  "Sinew": {
    "Store": { "Provider": "DynamoDb", "Schema": "loyalty-sinew-" },
    "Relay": { "Mode": "Cdc", "BatchSize": 100 }
  }
}
```

Credentials come from the default AWS chain: EKS Pod Identity, IRSA or an ECS task role. No keys in configuration.

A handler adds its writes to the unit of work's transaction:

```csharp
public sealed class RecordPendingPoints(IDynamoDbUnitOfWork uow, IMessageContext message, IDispatcher dispatcher)
    : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        var points = (int)Math.Floor(evt.Total);
        var pk = $"TENANT#{message.Tenant}#CUSTOMER#{evt.CustomerId}";

        uow.Add(new TransactWriteItem
        {
            Put = new Put
            {
                TableName = "loyalty",
                Item = new()
                {
                    ["pk"] = new AttributeValue(pk),
                    ["sk"] = new AttributeValue($"PENDING#{evt.OrderId}"),
                    ["points"] = new AttributeValue { N = points.ToString(CultureInfo.InvariantCulture) },
                },
            },
        });

        uow.Add(new TransactWriteItem
        {
            Update = new Update
            {
                TableName = "loyalty",
                Key = new() { ["pk"] = new AttributeValue(pk), ["sk"] = new AttributeValue("ACCOUNT") },
                UpdateExpression = "ADD pending :p",
                ExpressionAttributeValues = new() { [":p"] = new AttributeValue { N = points.ToString(CultureInfo.InvariantCulture) } },
            },
        });

        await dispatcher.PublishAsync(new PointsPending(evt.CustomerId, evt.OrderId, points), ct);
    }
}
```

After the handler returns, the framework adds the inbox item and the `PointsPending` outbox item, and sends one `TransactWriteItems` request.

## How it works

At commit, the transaction contains:

1. Your items, in the order you added them.
2. An idempotency receipt `Put` (for an `[Idempotent]` command) or an inbox `Put` (for a consumer), with `attribute_not_exists(pk)`.
3. One outbox `Put` per message published, sent or scheduled.
4. The saga state `Put` with a version condition, for a saga.

The framework sets `ClientRequestToken` to the unit of work's ID, so if the SDK retries the same request after a timeout, DynamoDB applies it at most once within its idempotency window.

**Duplicates.** A redelivered message fails the inbox condition. DynamoDB cancels the whole transaction with `TransactionCanceledException`; the framework finds `ConditionalCheckFailed` on its own inbox item in `CancellationReasons`, treats the message as a duplicate, and settles it. A condition failure on one of your items is your business outcome and is surfaced as the exception.

**No savepoints.** `IUnitOfWork.SavepointAsync` throws `NotSupportedException`. Nothing is written until commit, so decide before adding items.

## Item design

Prefix every partition key with the tenant, and design keys around the unit of work.

| Table | Partition key (`pk`) | Sort key (`sk`) | Notes |
|---|---|---|---|
| `loyalty` (yours) | `TENANT#{tenant}#CUSTOMER#{customerId}` | `ACCOUNT`, `PENDING#{orderId}` | Your design |
| `…-outbox` | `TENANT#{tenant}#KEY#{orderingKey}` (or `#MSG#{messageId}` when unordered) | `{messageId}` | Streams enabled (`NEW_IMAGE`); `txid`, `txseq`, `txcount`; TTL |
| `…-inbox` | `TENANT#{tenant}#{consumer}#{messageId}` | — | `payload_hash`; TTL = dedupe retention |
| `…-receipts` | `TENANT#{tenant}#{caller}#{route}#{clientKey}` | — | `request_hash`, response; TTL = idempotency window |
| `…-sagas` | `TENANT#{tenant}#{sagaType}#{correlationId}` | — | `version`, processed-message set |

Outbox items share a partition key per ordering key, so messages for one order land in the same table partition. Unordered messages use their message ID, which spreads writes evenly. The full item definitions are in [message store schema](/design/message-store-schema).

Create the outbox table with streams and TTL:

```bash
aws dynamodb create-table \
  --table-name loyalty-sinew-outbox \
  --attribute-definitions AttributeName=pk,AttributeType=S AttributeName=sk,AttributeType=S \
  --key-schema AttributeName=pk,KeyType=HASH AttributeName=sk,KeyType=RANGE \
  --billing-mode PAY_PER_REQUEST \
  --stream-specification StreamEnabled=true,StreamViewType=NEW_IMAGE

aws dynamodb update-time-to-live \
  --table-name loyalty-sinew-outbox \
  --time-to-live-specification Enabled=true,AttributeName=expires_at
```

`dotnet sinew store migrate --provider DynamoDb` creates all framework tables this way, and `dotnet sinew topology --format terraform` emits them for your infrastructure pipeline.

## Transaction limits

| Limit | Value | What it means for you |
|---|---|---|
| Items per transaction | 100 | Your items plus the framework's: one receipt or inbox item, one per staged message, saga state |
| Transaction size | 4 MB | Total of all items |
| Item size | 400 KB | Large message payloads go through [claim check](/guide/durability/claim-check) |
| Scope | One account and one region | Tables in another region cannot join |
| Same item twice | Not allowed in one transaction | Combine your updates to one item |
| Capacity | Transactional writes consume twice the write capacity of normal writes | Size on-demand or provisioned capacity for it |

The framework counts items and estimates size before sending, and throws `StoreTransactionLimitException` naming the route. A handler that cannot fit (for example, a bulk points adjustment for 500 customers) should publish one message per customer, or declare `[Dedupe(DedupeStrategy.HandlerIsIdempotent)]` and write in its own batches; startup lists such routes.

## DynamoDB Streams relay

The relay reads the outbox table's stream. Signal mode is not available on DynamoDB.

- **Shards and leases.** Stream shards are leased to relay instances through `ILeaseStore` (the `…-leases` table), with fencing tokens. A parent shard is read to its end before its children, so changes to one table partition are read in order.
- **Ordering.** DynamoDB documents stream ordering per item. Because outbox items for one ordering key share a partition key, they are read from one shard lineage, and the relay additionally sends them in message-ID order within each read batch.
- **Transactions are not atomic in the stream.** Records from one `TransactWriteItems` may interleave with records from other transactions, and items with different partition keys arrive on different shards. The relay never infers transaction boundaries from stream order. Each outbox item carries the framework's own transaction ID (`txid`), its position (`txseq`) and the item count (`txcount`). The relay uses them to send one transaction's messages for the same destination in staging order and to know when it has seen all of them.
- **Checkpoints.** A shard's sequence number is checkpointed only after the broker acknowledges everything before it. A crash re-sends from the checkpoint; consumers drop the duplicates.
- **REMOVE records** (TTL deletes and any manual deletes) are ignored.

### 24-hour retention

Stream records are kept for 24 hours. If the relay is down longer, records are gone from the stream, but the outbox items are not: they live until their TTL (2 days by default). On restart, the relay detects that its checkpoint is older than the stream's trim horizon and runs a parallel `Scan` of the outbox table for items created after its last checkpoint time, re-sending them. Consumers drop duplicates.

Alert on relay stream lag long before 24 hours (start with 15 minutes), and keep outbox TTL longer than the longest outage you will recover from.

### Serverless hosting

On AWS Lambda, the serverless host can use a DynamoDB Streams event source mapping instead of its own shard reader. The function runs the same relay code per batch and reports failures with partial batch responses so a failed record is retried without re-sending the whole batch. See [hosting](/guide/hosting).

## TTL cleanup

| Item | `expires_at` |
|---|---|
| Outbox | Created + 2 days |
| Inbox | Processed + `Dedupe:RetentionDays` |
| Receipt | Created + the route's idempotency window |
| Saga tombstone | Completed + saga retention (7 days by default) |
| Quarantine | Quarantined + `Quarantine:RetentionDays` |

TTL deletes are not immediate (AWS documents a delay of up to a few days) and cost no write capacity. The framework treats an item past `expires_at` as absent, so a slow delete never resurrects an expired receipt.

## Tenancy

- **Shared:** tenant prefix on every partition key (`Isolation.PartitionKey`). The framework builds its own keys with the prefix; your keys should follow the same pattern.
- **Per-tenant workloads:** when a workload serves exactly one tenant, an IAM condition on `dynamodb:LeadingKeys` can restrict its role to that tenant's key prefix, so a bug cannot read another tenant's items.
- **Dedicated:** a large brand gets its own tables (a different `TablePrefix` and business table names) or its own account through the tenant catalog. Each outbox table has its own stream and relay leases.

## Global tables

Transactions are atomic only in the region where they run; replicas receive the items later and not atomically. Every replica has its own stream, so running the relay in every region would send every message once per region. Run the relay only in each tenant's home region, as recorded in the tenant catalog. Consumers deduplicate on the logical message ID, so a message re-sent after a regional failover is still recognised. See [cells and regions](/guide/hyperscale/cells-and-regions).

## Failure behaviour

| Failure | Behaviour |
|---|---|
| `ConditionalCheckFailed` on the framework's inbox item | Duplicate; settled without effects |
| `ConditionalCheckFailed` on your item | Your business outcome; the exception reaches your error policy |
| `TransactionConflict` (concurrent transaction on the same item) | Transient; retried |
| Throttling (`ProvisionedThroughputExceeded`, on-demand limits) | Transient; retried with the SDK's backoff |
| Over 100 items or 4 MB | `StoreTransactionLimitException` before sending |
| Relay down under 24 hours | Resumes from its stream checkpoint |
| Relay down over 24 hours | Catch-up scan from the outbox table; duplicates dropped by consumers |
| Relay down longer than outbox TTL | Messages lost. Alert well before this and raise outbox TTL if your recovery time needs it |

## Testing

DynamoDB Local supports transactions and streams for integration tests. The store conformance kit includes the item-limit test, the duplicate condition test and cross-tenant leakage tests.

```csharp
[Fact]
public async Task Duplicate_OrderPlaced_records_points_once()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddLoyaltyModule();
        s.ConfigureSinew(o => o.UseDynamoDb(d => d.ServiceUrl = dynamoLocal.Url));
    }, tenants: ["seller-42"]);

    var evt = new OrderPlaced(orderId, customerId, lines, 120m);
    var id = Guid.CreateVersion7();
    await host.DeliverAsync(evt, messageId: id, tenant: "seller-42");
    await host.DeliverAsync(evt, messageId: id, tenant: "seller-42");

    (await PendingPoints(host, "seller-42", customerId)).Should().Be(120);
    host.Published<PointsPending>().Should().ContainSingle();
}
```

## Related

- [Message stores](/guide/stores/)
- [Cosmos DB](/guide/stores/cosmos-db)
- [Amazon SQS and SNS](/guide/transports/amazon-sqs-sns)
- [AWS](/guide/cloud/aws)
- [Multi-tenancy](/guide/multi-tenancy)
- [Message store schema](/design/message-store-schema)
