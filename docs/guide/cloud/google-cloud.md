# Google Cloud

This page shows the e-commerce platform running on Google Cloud end to end: which transport carries commands and events, which database each service uses, how the relay reads changes, where claim-check payloads and keys live, how workloads authenticate, where they run and where telemetry goes. Feature code is the same as on [Azure](/guide/cloud/azure) and [AWS](/guide/cloud/aws); only configuration and infrastructure change.

## Reference architecture

| Concern | Choice on Google Cloud | Why |
|---|---|---|
| Remote commands (`AuthorizePayment`, `VoidPayment`) | Pub/Sub topics with ordering keys (`OrderId`) | Per-order sequence with many consumers |
| Payment events to the saga | Pub/Sub topic `payments`, subscription `orders-payments` with ordering | Moderate volume, attribute filters available |
| High-volume events (`OrderPlaced`, `StockReserved`, `PriceChanged`) | Managed Service for Apache Kafka through the [Kafka adapter](/guide/transports/kafka) | Partitions, key-parallel consumers, offset-checkpoint dedupe; Kafka 3.7.1, so consumer groups only |
| Clickstream (`ProductViewed`) | Managed Kafka topic, best effort | No outbox |
| Catalog, Orders, Inventory store | AlloyDB or Cloud SQL for PostgreSQL (Orders sharded by customer, Inventory by SKU) | Database transaction; logical decoding for CDC |
| Payments store | Cloud SQL for SQL Server | Team standard |
| Cart, Shipping store | Cloud SQL for PostgreSQL | Spanner support is deferred, and Cosmos DB and DynamoDB are not available, so the NoSQL services use PostgreSQL here |
| Relay | CDC on PostgreSQL at T3; signal relay or SQL Server CDC on Cloud SQL for SQL Server | Datastream cannot write to Pub/Sub or Kafka, so it is not used |
| Claim check | Cloud Storage | Payloads above the transport limit |
| Payload encryption | Cloud KMS key wrapping a local data key | Cloud KMS encrypts at most 64 KiB, so envelope encryption is required anyway |
| Secrets | Secret Manager | Database passwords, Confluent keys if used |
| Workload identity | Workload Identity Federation (GKE and outside Google Cloud); attached service accounts on Cloud Run | No service account keys |
| Hosting | GKE for relays and consumers; Cloud Run for HTTP services; Cloud Run functions for the payment webhook | Cloud Run stops CPU after a response unless instance-based billing is on |
| Telemetry | OpenTelemetry to Cloud Trace and Cloud Monitoring | Traces and metrics across brokers |

```mermaid
sequenceDiagram
    participant O as Orders (GKE)
    participant DB as AlloyDB
    participant K as Managed Kafka
    participant I as Inventory (GKE)
    participant PS as Pub/Sub
    participant P as Payments (GKE)
    O->>DB: order + outbox (one transaction)
    DB-->>K: CDC relay: OrderPlaced (key OrderId)
    K->>I: ReserveStock + offset checkpoint
    I-->>K: StockReserved
    K->>O: CheckoutSaga
    O->>PS: AuthorizePayment (ordering key OrderId)
    PS->>P: AuthorizePaymentHandler
    P-->>PS: PaymentAuthorized (topic payments)
    PS->>O: CheckoutSaga publishes OrderConfirmed
```

### Alternatives

- **Pub/Sub only (T1–T2).** Put `orders` and `inventory` on Pub/Sub with ordering keys. Simpler to operate; consumers use the inbox instead of offset checkpoints, and the adapter parks failures rather than relying on redelivery.
- **Share groups.** Managed Kafka runs 3.7.1 and has no share groups. Put unordered work queues on Pub/Sub, or use Confluent Cloud on Google Cloud if you need share groups.
- **Eventarc** has no ordering and limits events to 512 KB–1 MB. It is not a primary transport; reach it through [Dapr](/guide/transports/dapr) if needed.
- **Pub/Sub Lite** shuts down on 31 January 2027 and has no adapter.

## Complete configuration: Orders service

```json
{
  "ConnectionStrings": {
    "Orders": "Host=10.20.0.5;Database=orders;Username=orders-app@shop-prod.iam;Ssl Mode=Require",
    "Kafka": "bootstrap.shop-kafka.australia-southeast1.managedkafka.shop-prod.cloud.goog:9092"
  },
  "Sinew": {
    "ServiceName": "orders",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": {
        "Provider": "Kafka",
        "ConnectionStringName": "Kafka",
        "Sasl": { "Mechanism": "OAuthBearer", "TokenProvider": "GoogleCloud" },
        "Client": { "security.protocol": "SASL_SSL" },
        "PartitionCount": 32
      },
      "commands": {
        "Provider": "GooglePubSub",
        "ProjectId": "shop-prod",
        "AckDeadline": "00:01:00",
        "ExactlyOnce": true,
        "RetentionDuration": "7.00:00:00",
        "DeadLetterMaxAttempts": 20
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
    "ClaimCheck": { "Provider": "GoogleCloudStorage", "Bucket": "shop-claim-check-au", "Prefix": "orders/" },
    "Encryption": { "Provider": "GoogleCloudKms", "KeyId": "projects/shop-prod/locations/australia-southeast1/keyRings/messaging/cryptoKeys/orders" }
  }
}
```

Notes:

- `ExactlyOnce` reduces redeliveries on the pull subscriptions in the same region; the consumer's dedupe record stays the authority.
- `RetentionDuration` stays at or below `Dedupe.RetentionDays`. Pub/Sub retention can be up to 31 days, and seeking back further than dedupe retention would bring back messages whose dedupe records expired. Startup warns when that is possible.
- The relay publishes to Pub/Sub through a regional endpoint in the same region as the subscribers, because ordering requires same-region publishing.
- Pub/Sub routes in the same service use the inbox; offset checkpoints apply to the Kafka routes only.

Program.cs adds telemetry through an OpenTelemetry Collector that exports to Cloud Trace and Cloud Monitoring:

```csharp
builder.Services.AddSinew();
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Sinew").AddOtlpExporter())
    .WithMetrics(m => m.AddMeter("Sinew").AddOtlpExporter());
```

## Identity and access

| Workload | Identity | Permissions |
|---|---|---|
| Orders | Kubernetes service account `orders`, through Workload Identity Federation for GKE | Managed Kafka: produce `orders`, consume `inventory`; `roles/pubsub.publisher` on `payments-commands`; `roles/pubsub.subscriber` on `orders-payments`; object create and read on the claim-check prefix; encrypt and decrypt with the `orders` key |
| Inventory | Kubernetes service account `inventory` | Managed Kafka: consume `orders`, produce `inventory` |
| Payments | Kubernetes service account `payments` | `roles/pubsub.subscriber` on subscription `payments`; `roles/pubsub.publisher` on topic `payments` |
| Payment webhook | Cloud Run functions service account | `roles/pubsub.publisher` on `payments-commands` |

Managed Kafka accepts SASL/OAUTHBEARER (with Google credentials), SASL/PLAIN and mTLS. `TokenProvider: GoogleCloud` uses Application Default Credentials, so the same configuration works on GKE, Cloud Run and, through Workload Identity Federation, on clusters outside Google Cloud.

## Data and CDC

| Store | Relay | Configuration |
|---|---|---|
| Cloud SQL for PostgreSQL | CDC by logical decoding | Set the `cloudsql.logical_decoding` flag; one replication slot per database |
| AlloyDB | CDC by logical decoding | Set the `alloydb.logical_decoding` flag |
| Cloud SQL for SQL Server | Signal relay, or CDC (polls every 5 s) | Enable CDC with `gcloudsql_cdc_enable_db` |
| Spanner | Deferred | Up to 80,000 mutations per commit; change streams when supported |

Datastream is not used: it cannot write to Pub/Sub or Kafka.

## Hosting on Cloud Run

Cloud Run stops CPU after a response unless instance-based billing is on. Relays and consumers do background work, so either:

- run them on Cloud Run with instance-based billing and minimum instances above zero, or
- run them as workers on GKE, and keep Cloud Run for HTTP services that only stage outbox rows.

An HTTP-only Orders service on Cloud Run with request-based billing still works if the relay runs elsewhere (CDC on GKE reading the Orders database). With Cloud Run functions, the outbox is flushed after commit within the invocation, and CDC or a scheduled sweeper is the backstop.

Scheduled messages need a running scheduler. On hosts that scale to zero, set the Pub/Sub transport's `Scheduling` to `CloudTasks`: Cloud Tasks (up to 30 days ahead) calls the service when a scheduled message is due, and the store remains the record, so cancellation still works.

## Local development with emulators

```yaml
# docker-compose.yml
services:
  pubsub:
    image: gcr.io/google.com/cloudsdktool/google-cloud-cli:emulators
    command: gcloud beta emulators pubsub start --host-port=0.0.0.0:8085 --project=shop-local
    ports: ["8085:8085"]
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
      "commands": { "Provider": "GooglePubSub", "ProjectId": "shop-local", "EmulatorHost": "localhost:8085", "ExactlyOnce": false }
    },
    "ClaimCheck": { "Provider": "GoogleCloudStorage", "Bucket": "shop-dev-claim-check", "Prefix": "local/" }
  }
}
```

With Aspire, add the same containers to the AppHost (`builder.AddKafka("Kafka")`, `builder.AddPostgres("pg")`, and `builder.AddContainer("pubsub", ...)` with the emulator command). `AutoProvision` creates topics, subscriptions with ordering and filters, and Kafka topics.

There is no Cloud Storage emulator in this setup; claim check points at a bucket in a development project, accessed with your `gcloud` application-default credentials. The Pub/Sub emulator does not prove IAM, exactly-once delivery, dead-letter policies or regional endpoints; test those in a development project.

## Topology export

```bash
dotnet sinew topology --format terraform > infra/messaging.tf
```

An excerpt for the `payments` routes:

```hcl
resource "google_pubsub_topic" "payments_commands" {
  name = "payments-commands"
}

resource "google_pubsub_topic" "payments_commands_dead_letter" {
  name = "payments-commands-dead-letter"
}

resource "google_pubsub_subscription" "payments" {
  name                         = "payments"
  topic                        = google_pubsub_topic.payments_commands.id
  enable_message_ordering      = true
  enable_exactly_once_delivery = true
  ack_deadline_seconds         = 60
  message_retention_duration   = "604800s"

  retry_policy {
    minimum_backoff = "10s"
    maximum_backoff = "600s"
  }

  dead_letter_policy {
    dead_letter_topic     = google_pubsub_topic.payments_commands_dead_letter.id
    max_delivery_attempts = 20
  }
}

resource "google_pubsub_subscription" "storefront_au_pricing" {
  name   = "storefront-au-pricing"
  topic  = google_pubsub_topic.pricing.id
  filter = "attributes.topic_1 = \"pricing\" AND attributes.topic_2 = \"au\""
}
```

Ordering and filters cannot be changed on an existing subscription. When a `[Subscribe]` pattern or an ordering requirement changes, the export generates a subscription with a new name; apply it, let the old one drain, then remove it. The export also emits Managed Kafka topics with partition counts. Commit the file and fail CI when it drifts from the manifest.

## Cost and operations

- **Filters save consumer work.** Non-matching messages are acknowledged automatically and never reach the subscriber, so attribute filters cut deserialization and handler cost for narrow subscribers such as one region's price cache.
- **Exactly-once has constraints.** It works only for pull and StreamingPull subscriptions in the same region; keep it on where those hold, off elsewhere.
- **Cloud Run billing.** Instance-based billing with minimum instances costs more than request-based billing at low traffic, but relays and consumers do not work without it. Running them on GKE is often cheaper for steady load.
- **CDC lowers database cost.** CDC writes only the outbox insert; signal mode adds claim, mark and cleanup writes per message.
- **Alerts to start with.** Oldest outbox row age, Kafka consumer lag per partition, oldest unacknowledged Pub/Sub message age, parked keys on ordered Pub/Sub routes, dead-letter topic messages mirrored into quarantine.

## Gotchas

| Provider behaviour | What to do |
|---|---|
| Pub/Sub: a redelivered message on an ordering key redelivers every later message for that key, can delay other keys, and its dead-letter topic is best effort and may lose order | Never rely on redelivery for ordered routes: the adapter parks the failing message in the store and acknowledges it, and the framework keeps order with its parked-key lane |
| Pub/Sub: a failed publish blocks that ordering key until the publisher resumes | The relay resumes the key and re-sends from the outbox in sequence |
| Pub/Sub exactly-once: pull subscriptions only, same region, publish duplicates still possible | Optimisation only; dedupe records stay the authority |
| Pub/Sub ordering is set when the subscription is created and needs same-region publishing | Export ordered subscriptions with ordering on; publish through regional endpoints |
| Pub/Sub attribute filters are immutable; non-matching messages are acknowledged automatically | New subscription per filter change; widening a filter does not bring back skipped messages |
| Pub/Sub has no native scheduling | The store schedules; Cloud Tasks as an optional hand-off (≤ 30 days) |
| Managed Kafka runs Kafka 3.7.1 | No share groups; consumer groups only |
| Datastream cannot write to Pub/Sub or Kafka | Logical decoding or polling for the relay |
| Pub/Sub Lite shuts down on 31 January 2027 | No adapter |
| Eventarc: no ordering, 512 KB–1 MB events | Not a primary transport; through Dapr if needed |
| Cloud Run stops CPU after a response unless instance-based billing is on | Instance-based billing and minimum instances for relays and consumers, or run them on GKE |
| Cloud KMS encrypts at most 64 KiB | Payload encryption always uses a local data key wrapped by the Cloud KMS key |

## Related

- [Google Pub/Sub](/guide/transports/google-pubsub)
- [Kafka](/guide/transports/kafka)
- [PostgreSQL store](/guide/stores/postgresql)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Payload encryption](/guide/security/encryption)
- [Hosting](/guide/hosting)
