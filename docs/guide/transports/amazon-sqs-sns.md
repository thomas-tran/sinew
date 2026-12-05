# Amazon SQS and SNS

The Amazon SQS adapter sends remote commands to SQS queues and publishes integration events to SNS topics that fan out to one SQS queue per subscribing service. It supports standard, FIFO and fair queues, SNS filter policies for [topics](/guide/messaging/topics-and-broadcast), and SQS delays up to 15 minutes. Use it for commands and moderate-volume events on AWS; use [Kafka on Amazon MSK](/guide/transports/kafka) for high-volume ordered streams.

## Quick start

```bash
dotnet add package Sinew.Transport.AmazonSqs
```

```json
{
  "ConnectionStrings": {
    "Payments": "Server=shop-payments.xxxx.ap-southeast-2.rds.amazonaws.com;Database=payments;User Id=payments_app"
  },
  "Sinew": {
    "ServiceName": "payments",
    "Store": { "Provider": "SqlServer", "ConnectionStringName": "Payments" },
    "Transports": {
      "commands": { "Provider": "AmazonSqs", "Region": "ap-southeast-2" }
    },
    "Routes": { "payments.*": "commands" }
  }
}
```

```csharp
o.AddTransport("commands", t => t.UseAmazonSqs(sqs => sqs.Region = "ap-southeast-2"));
o.Route("payments.*").To("commands");
```

`AuthorizePayment` carries `[property: OrderingKey] Guid OrderId`, so the adapter provisions `payments-commands.fifo` with `MessageGroupId` set to the order ID. `PaymentAuthorized` and `PaymentDeclined` go to the SNS topic `payments`, and Orders reads them from its queue `orders-payments`.

## When to use it

| Good fit | Poor fit |
|---|---|
| Commands with one consumer | Ordered streams at T3–T4 (use MSK) |
| Event fan-out to a few services, with attribute filters | Replay of history (SQS deletes consumed messages) |
| Lambda consumers | Delays longer than 15 minutes at the broker (the store holds them instead) |
| Tenant isolation on shared queues (fair queues) | Payloads above 1 MiB without claim check |

## Queue types

| Type | Ordering | Dedupe | Throughput | Adapter uses it for |
|---|---|---|---|---|
| Standard | None | None | Highest | Unordered commands and event subscriptions |
| FIFO (`.fifo`) | Per `MessageGroupId`; a group blocks while a message is in flight | Deduplication ID, 5-minute window | Lower; high-throughput mode limits vary by Region | Ordered routes |
| Fair queue (standard queue with message groups) | None | None | Standard | Unordered routes when tenancy is on: the tenant is the message group ID, which reduces noisy-neighbour effects without the cost of ordering |

With `QueueType` set to `Auto` (the default), the adapter provisions a FIFO queue for an ordered route and a standard queue otherwise. Startup refuses an ordered route on a standard queue unless the route is `.Sharded(n)`.

## Authentication

| Hosting | Credentials |
|---|---|
| EKS | IAM role through EKS Pod Identity or IRSA |
| ECS | Task role |
| Lambda | Execution role |
| EC2 | Instance profile |
| Developer laptop | AWS SSO profile (`AWS_PROFILE`) |
| LocalStack | Dummy credentials and `ServiceUrl` |

The adapter uses the AWS SDK default credential chain, so no secret appears in configuration. A minimal policy for Payments:

| Principal | Actions | Resources |
|---|---|---|
| Payments (consumer) | `sqs:ReceiveMessage`, `sqs:DeleteMessage`, `sqs:ChangeMessageVisibility`, `sqs:GetQueueAttributes` | `payments-commands.fifo` |
| Payments (producer) | `sns:Publish` | Topic `payments` |
| Orders (producer of commands) | `sqs:SendMessage` | `payments-commands.fifo` |

If queues use KMS encryption, grant the matching KMS key permissions too. `AutoProvision` needs create permissions and is meant for development only.

## Options

| Key | Default | Meaning |
|---|---|---|
| `Region` | SDK default | AWS Region |
| `ServiceUrl` | None | Endpoint override, for example LocalStack at `http://localhost:4566` |
| `QueueType` | `Auto` | `Auto`, `Standard` or `Fifo` |
| `FairQueues` | `true` when tenancy is on | Set the tenant as message group ID on standard queues |
| `VisibilityTimeout` | `00:00:30` | Initial visibility on receive (0 s–12 h); extended while the handler runs |
| `WaitTimeSeconds` | `20` | Long polling (maximum 20 s) |
| `MaxReceiveCount` | `20` | Redrive policy on provisioned queues; set above the framework's retry budget |
| `RetentionPeriod` | `4.00:00:00` | Retention on provisioned queues, up to 14 days |
| `RawMessageDelivery` | `true` | SNS subscriptions deliver the envelope body and attributes unchanged |
| `SnsMaxMessageBytes` | `262144` | Configured SNS topic size, 256 KiB by default, up to 1 MiB |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes` (default 1 MiB), `ScheduleHandOffWindow`, `MaxLeaseRenewal` |

## Topology mapping

| Logical element | AWS |
|---|---|
| Remote command family `payments` | SQS queue `payments-commands` (`payments-commands.fifo` when ordered) |
| Integration event family `payments` | SNS topic `payments` (`payments.fifo` when ordered) |
| Subscribing service `orders` | SQS queue `orders-payments`, subscribed to the topic with raw message delivery |
| Ordering key | `MessageGroupId` on FIFO queues and FIFO topics |
| Tenant (fair queues) | `MessageGroupId` on standard queues |
| Message ID | `MessageDeduplicationId` on FIFO queues and topics |
| Topic template `pricing.{Region}.{Category}` | SNS topic `pricing`; resolved topic in message attributes |
| `[Subscribe("pricing.au.*")]` | Subscription filter policy on those attributes |
| Broadcast to all instances | A temporary queue per instance subscribed to the topic, deleted on shutdown |

### SNS to SQS fan-out

Each subscribing service owns one queue per event family it consumes, subscribed to that family's SNS topic. Raw message delivery is on, so the SQS message body is the envelope payload exactly as stored in the outbox, and envelope fields arrive as SQS message attributes. Without raw delivery, SNS wraps the body in its own JSON and the payload hash used for ID-conflict checks would not match; the adapter refuses to consume from a subscription with raw delivery off.

Ordered fan-out uses an SNS FIFO topic delivering to SQS FIFO queues. SNS FIFO topics deliver only to SQS, so ordered events cannot fan out to Lambda or HTTP subscribers directly.

### Filter policies for topics

For a topic template, the adapter writes the resolved topic into message attributes: `topic` holds the full value (`pricing.au.electronics`) and `topic_1`, `topic_2`, `topic_3` hold each level. A `[Subscribe]` pattern becomes a filter policy with `FilterPolicyScope` set to `MessageAttributes`:

| Pattern | Filter policy |
|---|---|
| `pricing.au.electronics` | `{"topic": ["pricing.au.electronics"]}` |
| `pricing.au.*` | `{"topic_1": ["pricing"], "topic_2": ["au"]}` |
| `pricing.*.electronics` | `{"topic_1": ["pricing"], "topic_3": ["electronics"]}` |
| `pricing.#` | `{"topic": [{"prefix": "pricing."}]}` |

SNS also supports filtering on the message body (`FilterPolicyScope` = `MessageBody`). The adapter does not use it, because body filters would couple the subscription to the payload schema and would not work on encrypted payloads.

## Ordering with FIFO queues

On a FIFO queue, SQS delivers one message group in order and blocks the group while a message is in flight. That is per-key order across competing consumers, but it has a cost: a failing message would block its group, and every later message for that order, until it succeeds or is redriven.

The adapter therefore never leaves a failing message in a FIFO queue:

1. A handler fails with a transient error; the error policy says `ThenSchedule(...)`.
2. The consumer host writes the retry into the store and parks the key (`OrderId`).
3. It deletes the message from the queue, so the message group continues at the broker.
4. Later messages for the same order arrive and wait in the parked lane in memory; past the limit they move to the store's parked table and are deleted from the queue too.
5. When the retry succeeds, the parked messages run in their original order. When retries run out, the route's poison policy decides: `OnPoison.ParkKey` keeps the key blocked and alerts; `OnPoison.SkipAndContinue` quarantines the message and releases the key.

Other message groups never wait for the failing order. See [partitioning](/guide/messaging/partitioning).

## Delayed delivery

SQS supports `DelaySeconds` up to 15 minutes. The store owns every schedule:

- Scheduled messages and retries are outbox rows with a due time, cancellable in the business transaction.
- On standard queues, the relay sends a message with `DelaySeconds` once its due time is within `ScheduleHandOffWindow`, which is capped at 15 minutes.
- Longer delays, such as `SendCartReminder` in one hour or the checkout saga's 15-minute timeout plus jitter, stay in the store until they are within the window.
- On FIFO queues the adapter does not use per-message delays; the store holds the message until it is due.

## Dedupe

On FIFO queues and topics, `MessageDeduplicationId` is the Sinew message ID, so a relay resend inside the 5-minute window is dropped by SQS. This is an optimisation. The consumer's dedupe record stays the authority, because redelivery after a visibility timeout, a redrive or a resend after 5 minutes are not covered. Standard queues have no dedupe; the inbox does all of it.

## Dead letters and quarantine

Provisioned queues get a redrive policy to a dead-letter queue with `MaxReceiveCount` (20 by default), set above the framework's retry budget. The framework quarantines first, in the store; the DLQ is a backstop for messages that fail before the consumer host can record them (for example a crash loop during deserialization). The adapter polls each DLQ and copies its messages into quarantine with reason `BrokerDeadLettered`, so operators replay everything from one place.

## Long handlers and visibility

Visibility timeouts range from 0 seconds to 12 hours (30 seconds by default). The adapter receives with `VisibilityTimeout`, then extends visibility with `ChangeMessageVisibility` while the handler runs, up to `MaxLeaseRenewal`. If an extension fails, the handler is cancelled and its transaction rolls back; the message becomes visible again and is redelivered.

Long polling waits up to 20 seconds per receive, which reduces empty receives on quiet queues.

## Message size and claim check

| Service | Limit |
|---|---|
| SQS | 1 MiB (since August 2025); 10 messages per batch |
| SNS | 256 KiB by default, configurable to 1 MiB per topic |

The claim-check threshold follows the smaller of the two on a fan-out path. Events published to an SNS topic at its default size are checked against 256 KiB, not the SQS 1 MiB. Set `SnsMaxMessageBytes` to match each topic's configured size. Payloads above the threshold go to S3 through [claim check](/guide/durability/claim-check). Envelope attributes count against the adapter's size budget, so leave headroom.

The relay sends in batches of up to 10 messages per call.

## Multi-tenancy

| Option | How |
|---|---|
| Shared queues (default) | Tenant in the envelope; fair queues use the tenant as message group ID on standard queues |
| Queue per tenant group | Destinations per tenant group through the tenant catalog |
| Account per tenant | Region and credentials per tenant through the tenant catalog; strongest isolation |

## Lambda consumers

With `Sinew.Hosting.Serverless`, an SQS-triggered Lambda runs the same consumer pipeline. Lambda runs no background agents, so the outbox is flushed after commit within the invocation, and CDC or a timer-triggered sweeper is the backstop. The maximum Lambda timeout is 30 minutes; set the queue's visibility timeout above the function timeout so a message is not redelivered while the function still runs.

## Local development with LocalStack

```yaml
# docker-compose.yml
services:
  localstack:
    image: localstack/localstack
    ports: ["4566:4566"]
    environment:
      SERVICES: sqs,sns,s3
```

```json
// appsettings.Development.json
"Transports": {
  "commands": { "Provider": "AmazonSqs", "Region": "ap-southeast-2", "ServiceUrl": "http://localhost:4566" }
}
```

`AutoProvision` creates queues, topics, subscriptions and filter policies on startup. LocalStack is good for topology and filter tests; test IAM policies, KMS encryption and Region-specific FIFO throughput against a real account.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| SQS or SNS throttled or unavailable | Relay backs off; outbox rows stay Ready |
| Visibility extension fails | Handler cancelled, transaction rolled back, message redelivered; dedupe absorbs any late commit |
| Failing message on a FIFO queue | Parked in the store and deleted from the queue; the group keeps flowing |
| Subscription with raw delivery off | Startup error naming the subscription |
| Queue retention longer than dedupe retention | Startup warning; raise `Dedupe.RetentionDays` to at least the queue retention |

## Testing

Feature tests use the in-memory transport. The conformance kit runs against LocalStack for topology, filters and FIFO ordering, and against a real account in a nightly job for IAM and visibility behaviour.

## Limits

| Limit | Value |
|---|---|
| Message size | SQS 1 MiB; SNS 256 KiB default, configurable to 1 MiB |
| Batch | 10 messages |
| Delay | `DelaySeconds` ≤ 15 minutes; longer delays stay in the store |
| Visibility timeout | 0 s–12 h, default 30 s |
| Long polling | ≤ 20 s |
| Retention | ≤ 14 days |
| FIFO dedupe window | 5 minutes |
| SNS FIFO | Delivers only to SQS |

## Related

- [AWS reference architecture](/guide/cloud/aws)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
- [Scheduling](/guide/messaging/scheduling)
- [Claim check](/guide/durability/claim-check)
- [DynamoDB store](/guide/stores/dynamodb)
