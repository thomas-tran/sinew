# AWS

This page shows the e-commerce platform running on AWS end to end: which transport carries commands and events, which database each service uses, how the relay reads changes, where claim-check payloads and keys live, how workloads authenticate, where they run and where telemetry goes. Feature code is the same as on [Azure](/guide/cloud/azure) and [Google Cloud](/guide/cloud/google-cloud); only configuration and infrastructure change.

## Reference architecture

| Concern | Choice on AWS | Why |
|---|---|---|
| Remote commands (`AuthorizePayment`, `VoidPayment`, `ReleaseStock`) | SQS FIFO queues, `MessageGroupId` = order ID | Per-order sequence, native dedupe window, visibility extension |
| Payment events to the saga | SNS FIFO topic `payments` → SQS FIFO queue `orders-payments` | Ordered fan-out; SNS FIFO delivers only to SQS |
| High-volume events (`OrderPlaced`, `StockReserved`, `PriceChanged`) | Amazon MSK (Kafka 4.2, Standard brokers) through the [Kafka adapter](/guide/transports/kafka) | Partitions, key-parallel consumers, offset-checkpoint dedupe; share groups available on 4.2 Standard brokers |
| Clickstream (`ProductViewed`) | MSK topic, best effort | No outbox |
| Catalog, Orders, Inventory store | Aurora PostgreSQL (Orders sharded by customer, Inventory by SKU) | Database transaction; logical replication for CDC |
| Payments store | RDS for SQL Server | Team standard |
| Cart, Shipping store | DynamoDB, tenant prefix in partition keys | `TransactWriteItems`; DynamoDB Streams for CDC |
| Relay | CDC on Aurora PostgreSQL and DynamoDB at T3; signal relay or SQL Server CDC on RDS | RDS SQL Server CDC polls every 5 s |
| Claim check | S3 | Payloads above the SNS or SQS limit |
| Payload encryption | KMS key wrapping a local data key | Envelope encryption; per-tenant keys optional |
| Secrets | Secrets Manager | Database passwords, Confluent or Amazon MQ credentials if used |
| Workload identity | IAM roles through EKS Pod Identity or IRSA; ECS task roles; Lambda execution roles | No secrets in configuration |
| Hosting | EKS for relays and consumers; ECS for smaller services; Lambda for the payment webhook | Background agents need always-on compute |
| Telemetry | OpenTelemetry through ADOT to CloudWatch and X-Ray | Traces, metrics and logs across brokers |

```mermaid
sequenceDiagram
    participant O as Orders (EKS)
    participant A as Aurora PostgreSQL
    participant K as Amazon MSK
    participant I as Inventory (EKS)
    participant Q as SQS FIFO
    participant P as Payments (EKS)
    participant S as SNS FIFO
    O->>A: order + outbox (one transaction)
    A-->>K: CDC relay: OrderPlaced (key OrderId)
    K->>I: ReserveStock + offset checkpoint
    I-->>K: StockReserved
    K->>O: CheckoutSaga
    O->>Q: AuthorizePayment (group = OrderId)
    Q->>P: AuthorizePaymentHandler
    P-->>S: PaymentAuthorized
    S->>O: via SQS FIFO orders-payments
```

### Alternatives

- **RabbitMQ teams.** Amazon MQ for RabbitMQ runs 4.2 and 4.3 only, on `mq.m7g` instances, with no streams. It works with the [RabbitMQ adapter](/guide/transports/rabbitmq) for commands; delays use TTL and dead-letter exchanges or the store, because native quorum delays arrive in 4.4.
- **Smaller deployments (T1–T2).** Replace MSK with SNS → SQS for events. Throughput is lower and there is no replay, but there are fewer moving parts.
- **Tenant isolation without ordering.** Unordered command routes on standard queues use fair queues: the tenant is the message group ID, which reduces noisy-neighbour effects.

## Complete configuration: Orders service

```json
{
  "ConnectionStrings": {
    "Orders": "Host=shop-orders.cluster-xxxx.ap-southeast-2.rds.amazonaws.com;Database=orders;Username=orders_app;Ssl Mode=Require",
    "Kafka": "b-1.shopmsk.xxxx.kafka.ap-southeast-2.amazonaws.com:9098,b-2.shopmsk.xxxx.kafka.ap-southeast-2.amazonaws.com:9098"
  },
  "Sinew": {
    "ServiceName": "orders",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": {
        "Provider": "Kafka",
        "ConnectionStringName": "Kafka",
        "Sasl": { "Mechanism": "OAuthBearer", "TokenProvider": "AwsMskIam" },
        "Client": { "security.protocol": "SASL_SSL" },
        "PartitionCount": 32,
        "ReplicationFactor": 3
      },
      "commands": {
        "Provider": "AmazonSqs",
        "Region": "ap-southeast-2",
        "QueueType": "Auto",
        "SnsMaxMessageBytes": 1048576,
        "RetentionPeriod": "4.00:00:00"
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
    "ClaimCheck": { "Provider": "S3", "Bucket": "shop-claim-check-apse2", "Prefix": "orders/" },
    "Encryption": { "Provider": "AwsKms", "KeyId": "alias/shop-orders-messages" }
  }
}
```

Notes:

- The database password is read from Secrets Manager through the configuration provider, or replaced by IAM database authentication; it never appears in the file.
- `SnsMaxMessageBytes` must match the topic's configured size. The topology export sets the SNS topic to 1 MiB here; at the default 256 KiB, events above that threshold would go to S3.
- SQS routes in the same service fall back to the inbox, because offset checkpoints need an ordered log.
- `ReleaseStock` goes to MSK (`inventory-commands`) in the scenario. On AWS it can equally go to SQS FIFO by routing `inventory.release-stock` to `commands`.

Program.cs adds telemetry through the AWS Distro for OpenTelemetry collector:

```csharp
builder.Services.AddSinew();
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Sinew").AddOtlpExporter())
    .WithMetrics(m => m.AddMeter("Sinew").AddOtlpExporter());
```

## Identity and access

| Workload | Role (EKS Pod Identity) | Permissions |
|---|---|---|
| Orders | `shop-orders` | MSK: write `orders`, read `inventory` and `payments`-family topics it consumes; SQS `SendMessage` on `payments-commands.fifo`; receive, delete and change visibility on `orders-payments.fifo`; S3 put and get on `orders/`; KMS generate and decrypt data keys with `alias/shop-orders-messages` |
| Inventory | `shop-inventory` | MSK: read `orders`, write `inventory` |
| Payments | `shop-payments` | SQS receive, delete and change visibility on `payments-commands.fifo`; SNS publish on `payments.fifo` |
| Payment webhook | Lambda execution role | SQS `SendMessage` on `payments-commands.fifo` |

MSK IAM authentication works for .NET clients, so topic-level permissions are IAM policies rather than Kafka ACLs. EKS Pod Identity and IRSA both supply credentials through the AWS SDK default chain; the adapters need no code change for either.

## Data and CDC

| Store | Relay | Configuration |
|---|---|---|
| Aurora or RDS PostgreSQL | CDC by logical decoding | Set `rds.logical_replication`; one replication slot per database |
| RDS for SQL Server | Signal relay, or CDC (polls every 5 s) | Enable CDC with `rds_cdc_enable_db` |
| DynamoDB | DynamoDB Streams | Stream records from one transaction are not atomic and may interleave with other transactions; the CDC relay groups outbox items by the transaction ID it wrote itself |
| Aurora DSQL | Not supported | No `SKIP LOCKED`; at most 3,000 modified rows per transaction |

DynamoDB `TransactWriteItems` allows 100 items and 4 MB per transaction, and the outbox items share that budget with business items. A handler that would exceed it must be declared idempotent; startup reports such routes.

## Lambda

`Sinew.Hosting.Serverless` runs the same pipeline in Lambda:

- Lambda runs no background agents. The outbox is flushed after commit within the invocation; CDC or a scheduled sweeper is the backstop.
- The maximum timeout is 30 minutes, and 14 minutes for Amazon MQ and DocumentDB event sources. Keep handler timeouts below the function timeout, and the SQS visibility timeout above it.
- Use Lambda for spiky, short work such as the payment provider webhook (`PaymentWebhook` with `[Dedupe(Key = nameof(PaymentWebhook.EventId))]`). Keep relays and steady consumers on EKS or ECS.

## Local development with LocalStack

```yaml
# docker-compose.yml
services:
  localstack:
    image: localstack/localstack
    ports: ["4566:4566"]
    environment:
      SERVICES: sqs,sns,s3,dynamodb,kms
  kafka:
    image: apache/kafka
    ports: ["9092:9092"]
  postgres:
    image: postgres
    environment: { POSTGRES_PASSWORD: dev-only }
    ports: ["5432:5432"]
```

```json
// appsettings.Development.json
{
  "ConnectionStrings": {
    "Orders": "Host=localhost;Database=orders;Username=postgres;Password=dev-only",
    "Kafka": "localhost:9092"
  },
  "Sinew": {
    "Transports": {
      "events":   { "Provider": "Kafka", "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AmazonSqs", "Region": "ap-southeast-2", "ServiceUrl": "http://localhost:4566" }
    },
    "ClaimCheck": { "Provider": "S3", "Bucket": "claim-check", "ServiceUrl": "http://localhost:4566" },
    "Encryption": { "Provider": "AwsKms", "KeyId": "alias/dev", "ServiceUrl": "http://localhost:4566" }
  }
}
```

With Aspire, add the same containers to the AppHost (`builder.AddKafka("Kafka")`, `builder.AddPostgres("pg")`, and `builder.AddContainer("localstack", "localstack/localstack")` with an HTTP endpoint on 4566). `AutoProvision` creates queues, topics, subscriptions, filter policies and Kafka topics in Development.

What LocalStack does not prove: IAM policies, KMS key policies, MSK IAM authentication and Region-specific FIFO high-throughput limits. Run those checks in a development account.

## Topology export

```bash
dotnet sinew topology --format terraform > infra/messaging.tf
```

An excerpt for the `payments` routes:

```hcl
resource "aws_sqs_queue" "payments_commands_dlq" {
  name       = "payments-commands-dlq.fifo"
  fifo_queue = true
}

resource "aws_sqs_queue" "payments_commands" {
  name                        = "payments-commands.fifo"
  fifo_queue                  = true
  content_based_deduplication = false   # MessageDeduplicationId = message ID
  visibility_timeout_seconds  = 30
  receive_wait_time_seconds   = 20
  message_retention_seconds   = 345600
  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.payments_commands_dlq.arn
    maxReceiveCount     = 20
  })
}

resource "aws_sns_topic" "payments" {
  name       = "payments.fifo"
  fifo_topic = true
}

resource "aws_sns_topic_subscription" "orders_payments" {
  topic_arn            = aws_sns_topic.payments.arn
  protocol             = "sqs"
  endpoint             = aws_sqs_queue.orders_payments.arn
  raw_message_delivery = true
}

resource "kafka_topic" "orders" {
  name               = "orders"
  partitions         = 32
  replication_factor = 3
}
```

Subscriptions for topic templates include `filter_policy` and `filter_policy_scope = "MessageAttributes"`. The export also emits the SQS queue policies that let each SNS topic deliver to its subscriber queues. Commit the file and fail CI when it drifts from the manifest.

## Cost and operations

- **Batch everything.** SQS charges per request; the relay sends up to 10 messages per batch and consumers receive up to 10 per call with long polling (up to 20 s), which removes empty receives on quiet queues.
- **Claim check on fan-out.** On an SNS → SQS path, the threshold is the SNS topic size (256 KiB by default, configurable to 1 MiB), not the SQS 1 MiB. Configure topics to 1 MiB when payloads are near the default.
- **FIFO throughput.** High-throughput mode limits vary by Region. Spread load across many message groups (one per order), never one group per queue.
- **MSK broker type.** Share groups are production-ready on 4.2 Standard brokers, not Express. Choose Standard if any route uses `ConsumerMode: ShareGroup`.
- **CDC lowers database cost.** CDC writes only the outbox insert; signal mode adds claim, mark and cleanup writes per message.
- **Retention versus dedupe.** SQS retention can be up to 14 days. If you raise it above `Dedupe.RetentionDays`, raise dedupe retention too; startup warns otherwise.
- **Alerts to start with.** Oldest outbox row age, MSK consumer lag per partition, age of oldest SQS message, DLQ depth mirrored into quarantine, parked keys on FIFO routes.

## Gotchas

| Provider behaviour | What to do |
|---|---|
| SQS FIFO: 5-minute dedupe window, ordered per message group, a group blocks while a message is in flight | Deduplication ID = message ID; failing messages are parked in the store and deleted so the group continues |
| SQS `DelaySeconds` is at most 15 minutes | Longer delays stay in the store and are handed off within the window |
| SQS fair queues reduce noisy neighbours on standard queues without ordering cost | Tenant as message group ID on standard queues when tenancy is on |
| SNS FIFO delivers only to SQS; SNS default size 256 KiB, configurable to 1 MiB | Ordered fan-out uses SNS FIFO → SQS FIFO; claim-check threshold follows each topic's size |
| DynamoDB Streams: records from one transaction are not atomic and may interleave | The relay groups by its own transaction ID, never by stream order |
| DynamoDB `TransactWriteItems`: 100 items, 4 MB | Keep outbound messages per transaction small; declare idempotent handlers where the limit is exceeded |
| Aurora DSQL: no `SKIP LOCKED`, at most 3,000 modified rows per transaction | Not supported as a message store in version 1 |
| Amazon MQ for RabbitMQ: 4.2–4.3 only on `mq.m7g`, no streams | No native delayed messages or stream dedupe; store and inbox fill the gaps |
| MSK share groups: 4.2 Standard brokers only | Not on Express brokers |
| Lambda: 30-minute maximum, 14 minutes for MQ and DocumentDB sources | Keep long work on EKS or ECS, or in a workflow engine |

## Related

- [Amazon SQS and SNS](/guide/transports/amazon-sqs-sns)
- [Kafka](/guide/transports/kafka)
- [RabbitMQ](/guide/transports/rabbitmq)
- [DynamoDB store](/guide/stores/dynamodb)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Hosting](/guide/hosting)
