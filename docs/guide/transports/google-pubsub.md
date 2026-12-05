# Google Pub/Sub

The Google Pub/Sub adapter publishes integration events and remote commands to Pub/Sub topics and consumes them through one subscription per service, with ordering keys for per-key order and attribute filters for [topics](/guide/messaging/topics-and-broadcast). Use it for commands and events on Google Cloud. For Kafka-style partitioned streams on Google Cloud, use [Managed Service for Apache Kafka](/guide/transports/kafka).

## Quick start

```bash
dotnet add package Sinew.Transport.GooglePubSub
```

```json
{
  "ConnectionStrings": {
    "Orders": "Host=10.20.0.5;Database=orders;Username=orders-app@shop-prod.iam"
  },
  "Sinew": {
    "ServiceName": "orders",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": { "Provider": "GooglePubSub", "ProjectId": "shop-prod" }
    },
    "Routes": { "orders.*": "events", "inventory.*": "events", "payments.*": "events" }
  }
}
```

```csharp
o.AddTransport("events", t => t.UseGooglePubSub(ps => ps.ProjectId = "shop-prod"));
o.Route("orders.*").To("events");
```

`OrderPlaced` is published to topic `orders` with ordering key `OrderId`. Inventory reads it from subscription `inventory-orders`, created with message ordering enabled.

## When to use it

| Good fit | Poor fit |
|---|---|
| Commands and events on Google Cloud | Native delayed delivery (Pub/Sub has none) |
| Per-key order with many consumers | Relying on broker redelivery to keep order |
| Filtered fan-out with attribute filters | Changing a subscription's filter in place (filters are immutable) |
| Payloads up to 10 MB | Cross-region publishing on ordered routes |

## Authentication

| Hosting | Credentials |
|---|---|
| GKE | Workload Identity Federation for GKE, mapping the Kubernetes service account to a Google service account or IAM principal |
| Cloud Run, Cloud Run functions | The service's attached service account |
| AKS, EKS, on-premises | Workload Identity Federation with a credential configuration file; no service account keys |
| Developer laptop | `gcloud auth application-default login` |
| Emulator | None; `PUBSUB_EMULATOR_HOST` set |

The adapter uses Application Default Credentials. Grant `roles/pubsub.publisher` on the topics a service publishes to and `roles/pubsub.subscriber` on its own subscriptions. Avoid service account keys.

## Options

| Key | Default | Meaning |
|---|---|---|
| `ProjectId` | Required | Google Cloud project |
| `EmulatorHost` | `PUBSUB_EMULATOR_HOST` if set | Use the emulator |
| `AckDeadline` | `00:01:00` | Ack deadline on provisioned subscriptions (10–600 s); the client extends leases while handlers run |
| `ExactlyOnce` | `false` | Enable exactly-once delivery on provisioned pull subscriptions |
| `RetentionDuration` | `7.00:00:00` | Message retention on provisioned subscriptions, up to 31 days |
| `MinimumBackoff`, `MaximumBackoff` | `00:00:10`, `00:10:00` | Retry policy on provisioned subscriptions (0–600 s) |
| `DeadLetterMaxAttempts` | `20` | Dead-letter policy attempts (5–100); set above the framework's retry budget |
| `Scheduling` | `Store` | `Store`, or `CloudTasks` for serverless hosts (see below) |
| `CloudTasksQueue` | None | Queue path when `Scheduling` is `CloudTasks` |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes` (default 10 MB), `MaxLeaseRenewal` |

## Topology mapping

| Logical element | Pub/Sub |
|---|---|
| Integration event family `orders` | Topic `orders` |
| Remote command family `payments` | Topic `payments-commands` with one subscription, `payments` |
| Subscribing service `inventory` | Subscription `inventory-orders` |
| Ordering key | Pub/Sub ordering key; subscription created with message ordering enabled |
| Topic template `pricing.{Region}.{Category}` | Topic `pricing`; resolved topic in attributes |
| `[Subscribe("pricing.au.*")]` | Subscription filter on attributes |
| Broadcast to all instances | A subscription per instance with a short expiration, deleted on shutdown |

Envelope fields become message attributes (CloudEvents attributes with the `ce-` prefix, plus `traceparent`). Pub/Sub allows 100 attributes per message; the envelope uses about a dozen, and the adapter rejects propagated headers that would exceed the limit.

### Attribute filters for topics

The adapter writes `topic` (full resolved value) and `topic_1`, `topic_2`, `topic_3` (one per level). A pattern becomes a filter:

| Pattern | Subscription filter |
|---|---|
| `pricing.au.electronics` | `attributes.topic = "pricing.au.electronics"` |
| `pricing.au.*` | `attributes.topic_1 = "pricing" AND attributes.topic_2 = "au"` |
| `pricing.#` | `hasPrefix(attributes.topic, "pricing.")` |

Two Pub/Sub behaviours to plan for:

- **Filters are immutable.** You cannot change a subscription's filter after creation. Changing a `[Subscribe]` pattern means a new subscription; the topology export creates it under a new name and you delete the old one after it drains.
- **Non-matching messages are acknowledged automatically.** They never reach your consumer and cannot be replayed into that subscription later by widening the filter.

## Ordering keys

Message ordering is a subscription property, set when the subscription is created, and it requires publishing from the same region. The relay publishes with the ordering key and a regional endpoint, and the topology export sets `enable_message_ordering` on every subscription whose route is ordered. Startup verifies the subscription setting and refuses an ordered route on a subscription without it.

### Why the adapter parks failures instead of nacking

Pub/Sub keeps order by redelivering. When one message for an ordering key is redelivered, every later message for that key is redelivered too, and the redelivery can delay other keys. Pub/Sub's dead-letter topic is best effort and may lose order. Relying on broker redelivery would therefore turn one failing `ReserveStock` into a burst of redeliveries for that order and slower delivery for others.

So the adapter never relies on Pub/Sub redelivery on ordered routes:

1. A handler fails; the error policy schedules a retry.
2. The consumer host writes the retry to the store, parks the key and **acknowledges** the message.
3. Later messages for that key are acknowledged after being held in the parked lane (memory up to a limit, then the store's parked table).
4. The framework replays them in order when the retry succeeds, or applies the poison policy (`OnPoison.ParkKey` by default) when retries run out.

The key keeps flowing at the broker, and order is kept by the framework's own lane. See [partitioning](/guide/messaging/partitioning).

### Relay resume on publish failure

When a publish fails for an ordering key, the Pub/Sub client stops publishing that key until it is told to resume. The relay handles this: it marks the key's remaining outbox rows as not sent, calls resume for that key, and re-sends from the outbox in sequence, starting with the failed message. Other keys are not affected. The same message ID is used, so consumers dedupe any message that did get through.

## Exactly-once delivery

Exactly-once delivery works only for pull and StreamingPull subscriptions in the same region, and publish-side duplicates are still possible. With `ExactlyOnce` on, the adapter checks each acknowledgement result and treats a failed acknowledgement as a possible redelivery. It is an optimisation that reduces redeliveries; the consumer's dedupe record stays the authority. See [idempotency](/guide/durability/idempotency).

## Delayed delivery

Pub/Sub has no native scheduling. The store schedules: scheduled messages, `ThenSchedule(...)` retries and saga timeouts are outbox rows with a due time, and the relay publishes them when due. This needs a running relay.

On hosts that scale to zero (Cloud Run functions, Cloud Run without minimum instances), set `Scheduling` to `CloudTasks`. The relay then creates a Cloud Task (up to 30 days ahead) that calls the service's internal schedule endpoint when due, and the endpoint moves the row to Ready. The store stays the record, so cancellation in the business transaction still works: a cancelled task that fires finds no row and does nothing.

## Dead letters and quarantine

Provisioned subscriptions get a dead-letter topic with `DeadLetterMaxAttempts` (5–100) and exponential backoff (0–600 s). The framework quarantines first, in the store. The dead-letter topic is a backstop for messages that cannot reach the consumer host; the adapter reads it back into quarantine. Because Pub/Sub dead-lettering is best effort and may lose order, it is never part of the ordered-route design.

## Long handlers

The ack deadline is 10–600 seconds. The adapter's client extends the lease while the handler runs, up to `MaxLeaseRenewal`. If the lease is lost, the handler is cancelled and its transaction rolls back.

## Replay

Subscriptions can seek to a snapshot or a point in time within retention (up to 31 days). Seeking redelivers messages that were already processed; dedupe records catch them as long as `Dedupe.RetentionDays` covers the seek window. Startup warns when subscription retention exceeds dedupe retention. Projection rebuilds bypass dedupe explicitly and are rate-limited.

## Message size

Pub/Sub allows 10 MB of data and 100 attributes. Payloads above `MaxMessageBytes` go through [claim check](/guide/durability/claim-check) to Cloud Storage.

## Multi-tenancy

Default: shared topics with the tenant in attributes and in every key. Optional: a project per tenant group through the tenant catalog. A topic per tenant is avoided.

## Pub/Sub Lite

There is no adapter for Pub/Sub Lite, which shuts down on 31 January 2027. Use Pub/Sub or Managed Kafka.

## Local development with the emulator

```yaml
# docker-compose.yml
services:
  pubsub:
    image: gcr.io/google.com/cloudsdktool/google-cloud-cli:emulators
    command: gcloud beta emulators pubsub start --host-port=0.0.0.0:8085 --project=shop-local
    ports: ["8085:8085"]
```

```json
// appsettings.Development.json
"Transports": {
  "events": { "Provider": "GooglePubSub", "ProjectId": "shop-local", "EmulatorHost": "localhost:8085" }
}
```

`AutoProvision` creates topics and subscriptions, including filters and ordering. Test IAM, exactly-once delivery, dead-letter policies and regional endpoints against a real project.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Publish fails for an ordering key | Relay resumes the key and re-sends from the outbox in order |
| Handler fails on an ordered route | Retry in the store, key parked, message acknowledged |
| Lease lost | Handler cancelled, transaction rolled back, message redelivered |
| Subscription without ordering on an ordered route | Startup error |
| Filter change needed | New subscription; old one drained and deleted |

## Testing

Feature tests use the in-memory transport. The conformance kit runs against the emulator for topology, filters and ordering, and against a real project for exactly-once and dead-letter behaviour.

## Limits

| Limit | Value |
|---|---|
| Message | 10 MB data; 100 attributes |
| Ack deadline | 10–600 s, extended by the client |
| Dead-letter attempts | 5–100; best effort, may lose order |
| Retry backoff | 0–600 s |
| Retention | Up to 31 days |
| Exactly-once | Pull and StreamingPull, same region |
| Native scheduling | None; store or Cloud Tasks (≤ 30 days) |

## Related

- [Google Cloud reference architecture](/guide/cloud/google-cloud)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
- [Scheduling](/guide/messaging/scheduling)
- [Idempotency](/guide/durability/idempotency)
