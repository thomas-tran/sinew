# Azure

This page shows the e-commerce platform running on Azure end to end: which transport carries commands and events, which database each service uses, how the relay reads changes, where claim-check payloads and keys live, how workloads authenticate, where they run and where telemetry goes. Feature code is the same as on [AWS](/guide/cloud/aws) and [Google Cloud](/guide/cloud/google-cloud); only configuration and infrastructure change.

## Reference architecture

| Concern | Choice on Azure | Why |
|---|---|---|
| Remote commands (`AuthorizePayment`, `VoidPayment`) | Service Bus Premium queues with sessions | Per-message settlement, per-order sessions, native scheduling and DLQ |
| Payment events to the saga (`PaymentAuthorized`, `PaymentDeclined`) | Service Bus topic `payments` | Moderate volume, filtered subscriptions |
| High-volume events (`OrderPlaced`, `StockReserved`, `PriceChanged`) | Event Hubs Kafka endpoint (Premium), through the [Kafka adapter](/guide/transports/kafka) | Partitions, key-parallel consumers, offset-checkpoint dedupe; same adapter as on AWS and Google Cloud |
| Clickstream (`ProductViewed`) | Event Hubs, best effort | Firehose ingestion, no outbox |
| Catalog, Orders, Inventory store | Azure Database for PostgreSQL (Orders sharded by customer, Inventory by SKU) | Database transaction; logical decoding for CDC |
| Payments store | Azure SQL Database | Team standard; row-level security |
| Cart, Shipping store | Cosmos DB (NoSQL API), hierarchical partition key with tenant first | Transactional batch in one logical partition; change feed |
| Relay | CDC on PostgreSQL and Cosmos DB at T3; signal relay on Azure SQL Database | Azure SQL CDC runs on a fixed 20 s schedule with no SLA, too slow for the payment path |
| Claim check | Blob Storage | Payloads above the transport limit |
| Payload encryption | Key Vault key wrapping a local data key (AES-256-GCM). Built as the [Key Vault key provider](/guide/security/key-vault), not run against a real vault; the `Encryption` settings in the configuration sample below are the earlier design | Envelope encryption; per-tenant keys optional (not built) |
| Workload identity | Managed identity; AKS workload identity | No secrets in configuration |
| Hosting | AKS for relays and consumers; Container Apps for small services; Functions for the payment provider webhook | Background agents need always-on compute |
| Telemetry | OpenTelemetry to Azure Monitor | Traces, metrics and logs with `traceparent` across brokers |

```mermaid
sequenceDiagram
    participant App as Shopper app
    participant O as Orders (AKS)
    participant PG as PostgreSQL
    participant EH as Event Hubs (Kafka)
    participant I as Inventory (AKS)
    participant SB as Service Bus
    participant P as Payments (AKS)
    App->>O: POST /orders
    O->>PG: order + outbox (one transaction)
    PG-->>EH: CDC relay: OrderPlaced (key OrderId)
    EH->>I: ReserveStock, offset checkpoint in same transaction
    I-->>EH: StockReserved
    EH->>O: CheckoutSaga
    O->>SB: AuthorizePayment (session = OrderId)
    SB->>P: AuthorizePaymentHandler
    P-->>SB: PaymentAuthorized (topic payments)
    SB->>O: CheckoutSaga publishes OrderConfirmed
```

### Why Event Hubs Kafka endpoint rather than Service Bus for events

Service Bus topics would work for every event in the scenario at T1–T2. At peak-sale volume (T3), `orders` and `inventory` need partitions, key-parallel consumers and offset-checkpoint dedupe, which avoid a row per message in the consumer's database. Using the Kafka adapter against the Event Hubs Kafka endpoint keeps the same adapter and configuration shape as MSK on AWS and Managed Kafka on Google Cloud. The native [Event Hubs adapter](/guide/transports/azure-event-hubs) is the alternative if you prefer AMQP and Azure SDK tooling. Confluent Cloud on Azure is another option, and it is the one to pick if you need share groups.

## Complete configuration: Orders service

```json
{
  "ConnectionStrings": {
    "Orders": "Host=shop-orders.postgres.database.azure.com;Database=orders;Username=orders-app;Ssl Mode=Require",
    "Kafka": "shop-stream.servicebus.windows.net:9093",
    "ServiceBus": "shop-prod.servicebus.windows.net",
    "ClaimCheck": "https://shopclaimcheck.blob.core.windows.net"
  },
  "Sinew": {
    "ServiceName": "orders",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": {
        "Provider": "Kafka",
        "ConnectionStringName": "Kafka",
        "Sasl": { "Mechanism": "OAuthBearer", "TokenProvider": "AzureEntra" },
        "Client": { "security.protocol": "SASL_SSL" },
        "PartitionCount": 32
      },
      "commands": {
        "Provider": "AzureServiceBus",
        "ConnectionStringName": "ServiceBus",
        "Tier": "Premium",
        "DuplicateDetectionWindow": "00:10:00"
      }
    },
    "Routes": {
      "orders.*":    "events",
      "inventory.*": "events",
      "payments.*":  "commands"
    },
    "ScaleTier": "T3",
    "Relay": { "Mode": "Cdc", "BatchSize": 500 },
    "Dedupe": { "Default": "OffsetCheckpoint", "RetentionDays": 7 },
    "Idempotency": { "DefaultWindow": "24:00:00" },
    "Admission": { "Enabled": true },
    "Telemetry": { "SampleRatio": 0.1 },
    "ClaimCheck": { "Provider": "AzureBlob", "ConnectionStringName": "ClaimCheck", "Container": "orders" },
    "Encryption": { "Provider": "AzureKeyVault", "KeyId": "https://shop-kv.vault.azure.net/keys/orders-messages" }
  }
}
```

Notes:

- No connection string holds a secret. The Service Bus, Event Hubs and Blob Storage values are host names, so the adapters use `DefaultAzureCredential`. The PostgreSQL password, if you do not use Entra authentication for the database, comes from Key Vault through the configuration provider.
- `Dedupe.Default` is `OffsetCheckpoint` for Kafka consumer-group routes. Service Bus routes in the same service fall back to the inbox automatically, because offset checkpoints need an ordered log.
- Payments uses the same shape with `"Store": { "Provider": "SqlServer", ... }` and `"Relay": { "Mode": "Signal" }`.

Program.cs adds telemetry:

```csharp
builder.Services.AddSinew();
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Sinew"))
    .WithMetrics(m => m.AddMeter("Sinew"))
    .UseAzureMonitor();
```

## Identity and access

| Workload | Identity | Roles |
|---|---|---|
| Orders | AKS workload identity `orders` | Event Hubs Data Sender on `orders`, Data Receiver on `inventory`; Service Bus Data Sender on `payments-commands`, Data Receiver on subscription `orders` of topic `payments`; Storage Blob Data Contributor on container `orders`; Key Vault Crypto User on `orders-messages` |
| Inventory | AKS workload identity `inventory` | Event Hubs Data Receiver on `orders`, Data Sender on `inventory` |
| Payments | AKS workload identity `payments` | Service Bus Data Receiver on `payments-commands`, Data Sender on topic `payments` |
| Payment webhook | Function app system-assigned managed identity | Service Bus Data Sender on `payments-commands` |

Scope roles to entities, not namespaces. A producer that can write only its own topics cannot forge another service's events.

## Data and CDC

| Store | Relay | Configuration |
|---|---|---|
| Azure Database for PostgreSQL | CDC by logical decoding; typically sub-second | Enable logical replication on the server; one replication slot per database |
| Cosmos DB | Change feed | Near real-time, but the processor waits 5 s by default when idle: tune the poll delay for latency-sensitive routes |
| Azure SQL Database | Signal relay | CDC capture runs every 20 s with no SLA |
| Azure SQL Managed Instance | Signal relay, or CDC (polls every 5 s) | Use CDC only where a few seconds of delay is acceptable |

Cosmos DB transactional batches are limited to 100 operations and 2 MB within one logical partition, so the order, its idempotency receipt and its outbox documents must share the partition key (customer ID in the Cart and Shipping examples). Cross-partition transactions are in preview and not relied on.

## Local development with Aspire

```csharp
// AppHost/Program.cs
var builder = DistributedApplication.CreateBuilder(args);

var postgres   = builder.AddPostgres("pg");
var ordersDb   = postgres.AddDatabase("Orders");
var inventory  = postgres.AddDatabase("Inventory");
var kafka      = builder.AddKafka("Kafka");
var serviceBus = builder.AddAzureServiceBus("ServiceBus").RunAsEmulator();
var blobs      = builder.AddAzureStorage("storage").RunAsEmulator().AddBlobs("ClaimCheck");

builder.AddProject<Projects.Orders>("orders")
    .WithReference(ordersDb).WithReference(kafka).WithReference(serviceBus).WithReference(blobs)
    .WithSinewTopology();

builder.AddProject<Projects.Inventory>("inventory")
    .WithReference(inventory).WithReference(kafka)
    .WithSinewTopology();

builder.Build().Run();
```

`WithSinewTopology()` (from `Sinew.Aspire`) reads each project's manifest and declares its queues, topics and subscriptions on the emulator and Kafka container, so Development runs need no `AutoProvision`. Telemetry goes to the Aspire dashboard.

`appsettings.Development.json` drops the SASL settings for the local Kafka container and turns off encryption or points it at a development Key Vault.

Emulator limits to keep in mind: the Service Bus emulator caps messages at 256 KB and has no Entra ID. Test claim-check thresholds above 256 KB, Premium sizes and the identity path against a real namespace in a shared development subscription.

## Topology export

Production topology is reviewed infrastructure, generated from the manifest:

```bash
dotnet sinew topology --format bicep > infra/messaging.bicep
```

An excerpt for the `payments` routes:

```bicep
resource paymentsCommands 'Microsoft.ServiceBus/namespaces/queues@2022-10-01-preview' = {
  parent: serviceBus
  name: 'payments-commands'
  properties: {
    requiresSession: true
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
    lockDuration: 'PT1M'
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: true
  }
}

resource paymentsTopic 'Microsoft.ServiceBus/namespaces/topics@2022-10-01-preview' = {
  parent: serviceBus
  name: 'payments'
  properties: { requiresDuplicateDetection: true, duplicateDetectionHistoryTimeWindow: 'PT10M' }
}

resource ordersSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2022-10-01-preview' = {
  parent: paymentsTopic
  name: 'orders'
  properties: { requiresSession: true, lockDuration: 'PT1M', maxDeliveryCount: 10 }
}
```

Kafka topics on the Event Hubs Kafka endpoint are event hubs, so the export emits `Microsoft.EventHub/namespaces/eventhubs` resources with the partition count from the route. Run the export in CI and fail the build if the committed file differs, so topology changes appear in review next to the manifest diff.

## Cost and operations

- **Service Bus tier.** Standard caps messages at 256 KB. Premium allows 1 MB by default and up to 100 MB over AMQP, and is billed by provisioned capacity. Choose Premium for the payment path when you need predictable latency or large messages; otherwise Standard plus claim check is enough.
- **Event Hubs tier.** The Kafka endpoint needs Standard, Premium or Dedicated. Size partitions for peak at creation.
- **CDC lowers database cost.** Signal mode writes insert, claim, mark and cleanup per message; CDC writes only the insert, and cleanup is by partition drop. On the Orders PostgreSQL shards at T3 this is the largest saving.
- **Batching.** The relay sends with `ServiceBusMessageBatch` and Kafka producer batching with linger and compression. Larger `Relay.BatchSize` reduces operations per message.
- **Functions.** A Functions host runs no background agents. The outbox is flushed after commit within the invocation; run CDC or a timer-triggered sweeper as the backstop. Keep relays and consumers for steady traffic on AKS or Container Apps with minimum replicas.
- **Alerts to start with.** Oldest outbox row age, consumer lag per partition, Service Bus dead-letter count mirrored into quarantine, saga timeout rate, lease-lost rate.

## Gotchas

| Provider behaviour | What to do |
|---|---|
| Azure SQL Database CDC runs on a fixed 20 s schedule with no SLA | Keep the signal relay for SQL Server services that need sub-second delivery |
| Cosmos DB change feed processor waits 5 s by default when idle | Tune the poll delay on latency-sensitive routes |
| Cosmos DB transactional batch: 100 operations, 2 MB, one logical partition | Co-locate business document, receipt and outbox; keep outbound messages per transaction small |
| Service Bus lock is at most 5 minutes | The adapter renews it; keep handlers below `MaxLeaseRenewal` |
| Service Bus duplicate detection exists only on Standard and Premium, 20 s–7 days | Treat it as an optimisation; inbox stays the authority |
| Service Bus emulator: 256 KB cap, no Entra ID | Test large payloads and identity against a real namespace |
| Event Hubs Kafka endpoint not on Basic tier | Use Standard, Premium or Dedicated |
| Event Hubs Kafka endpoint: the adapter assumes consumer groups only | Put unordered work queues on Service Bus, or use Confluent Cloud for share groups |
| Key Vault keys must never encrypt payloads directly | Payload encryption always uses a local data key wrapped by the Key Vault key |

## Related

- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Azure Event Hubs](/guide/transports/azure-event-hubs)
- [Kafka](/guide/transports/kafka)
- [Cosmos DB store](/guide/stores/cosmos-db)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Hosting](/guide/hosting)
