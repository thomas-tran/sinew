---
title: RabbitMQ transport
description: Send and receive Sinew messages through RabbitMQ, with queues, fan-out exchanges, retry queues and a dead-letter queue, and its limits stated.
type: guide
area: transports
verified: 89eed6c
---

# RabbitMQ

The RabbitMQ adapter sends and receives messages through a RabbitMQ broker over AMQP 0-9-1. A destination is a durable queue, or a fan-out exchange with one queue per consumer. Rejected messages go to a dead-letter queue, and retries wait in TTL queues, so the consumer's failure policy works as on the other transports.

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against a RabbitMQ 4.1.8 container: the transport conformance kit, behaviour tests, a connection cut and restored, and an outbox-to-consumer run. Not verified: a cluster, a managed broker, TLS, a node failing during a send, and throughput or latency. The package is `Sinew.Transport.RabbitMq`; it is new in `1.0.0-rc.2`. Native AOT is not claimed. The decisions are in [ADR M17](/adr/M17-rabbitmq-transport).
:::

Use it when the broker is RabbitMQ already, or when you need an on-premises or cloud-neutral broker. Use [Azure Service Bus](/guide/transports/azure-service-bus) when you want a managed service with native duplicate detection and per-key sessions.

## Capabilities against the other transports

| Capability | RabbitMQ | Service Bus | Storage Queues |
|---|---|---|---|
| Fan-out to several consumers | Fan-out exchange, one queue per consumer | Topic and subscriptions | No |
| Ordering | One consumer at a time per queue (`SingleActiveConsumer`), when the destination is ordered | Per session | No |
| Duplicate detection | None. The consumer's inbox removes duplicates | Native window | None |
| Dead-letter queue | `<queue>.dead`, made by the adapter | Native | None |
| Delayed delivery | Not native. Retries use TTL queues | Native | Up to 7 days |
| Message size | 16 MiB default option | 256 KiB default option | 48 KiB |
| Lease renewal | None. The broker holds an unacknowledged message until the channel closes | Yes | Yes |
| Consumer modes | Competing consumers only | Competing, plus subscriptions | Competing only |

## Send and receive

The code below is from the test that runs the whole path against a broker: a staged event, the outbox relay, a queue, a `MessageConsumer`. It keeps the outbox in memory; a real service uses a durable store such as [PostgreSQL](/guide/stores/postgresql-message-store).

### Register the transport

`UseRabbitMq` takes an AMQP URI (`amqp://user:password@host:5672/vhost`, or `amqps://` for TLS), or a function that returns a configured `ConnectionFactory`. The factory must keep `AutomaticRecoveryEnabled` and `TopologyRecoveryEnabled` on, which is the client's default; registration refuses a factory that turns either off, because the receiver relies on them to resume after a connection loss.

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqOutboxEndToEndTests.cs#register{csharp}

A destination that is not mapped is a durable queue with the destination's name. Names starting `amq.` are refused. Do not put the password in source: read the URI from configuration or a secret store.

### Subscribe

With `UseHost()`, the consumer host starts the relay and one receiver per subscription. The code below creates a receiver by hand, which is what a custom host does.

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqOutboxEndToEndTests.cs#subscribe{csharp}

## Queues, exchanges and topology

| Destination | What the adapter uses |
|---|---|
| `options.Queue("orders")` or nothing | A durable queue `orders` |
| `options.Queue("orders", "shop.orders")` | A durable queue named `shop.orders` |
| `options.Exchange("order-events")` | A fan-out exchange `order-events`; each consumer reads its own queue `order-events.<consumer>` |
| `options.Subscription("order-events", "billing", "billing.order-events")` | Names the queue that the `billing` consumer reads |

### Keep an event until a queue is bound

RabbitMQ drops a message that is published to an exchange with no bound queue, and still confirms it. The outbox then marks the event as sent, and nothing reports the loss. This happens when a service sends before any consumer has started for the first time.

`RequireBoundQueue` (new in `1.1.0-rc.2`) makes that send fail. The relay logs the error, which names the exchange, keeps the event in the outbox and sends it again after a backoff:

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqOutboxEndToEndTests.cs#require-bound-queue{csharp}

It is off by default and set per exchange, because only you know whether an event may have no consumer:

| The event | Setting |
|---|---|
| Must reach a consumer, such as `OrderPlaced` | `Exchange(...).RequireBoundQueue(...)` |
| May have no consumer, such as a notification that others can subscribe to later | `Exchange(...)` only |

- **It blocks what comes after it.** While no queue is bound, the relay holds back the later messages of the same outbox shard, for other destinations too. Other shards go on.
- **One bound queue is enough.** If `billing` has bound its queue and `shipping` has not, the send succeeds and `shipping` misses the event. Start every consumer once, or create and bind its queue, before the first send.
- **A destination that is not mapped with `Exchange` is refused** when the transport is created. A send to a queue needs no setting: it already fails when the queue is missing.

### Topology modes

The topology mode says what the adapter does with queues and exchanges:

| `Topology` | Behaviour |
|---|---|
| `CreateMissing` (default) | Declares every queue, exchange, binding, retry queue and dead-letter queue it uses. A queue that exists with different arguments is refused by the broker, and the error names it. |
| `Existing` | Declares nothing. When a sender or receiver is created, each queue and retry queue is checked, and a missing one fails naming it. Create the retry queues and `<queue>.dead` yourself; the names are below. |
| `ExistingUnchecked` | No check, for a user without the right to inspect. A missing queue shows at the first send or receive. |

The default differs from Service Bus, where nothing is created unless you ask. A RabbitMQ application usually owns its queues, and a queue declared with the wrong arguments is refused rather than changed. Use `Existing` when a platform team manages the broker.

Queues are quorum queues, which are replicated and count deliveries. Set `QueueType = RabbitMqQueueType.Classic` for a single-node or development broker. A classic queue has no delivery count: the count is 1 for a first delivery and 2 after any redelivery, so `MaxDeliveryAttempts` counts retries only through the adapter's own retry copies.

### Permissions of the RabbitMQ user

[`sinew topology`](/guide/diagnostics#topology) lists the queues and exchanges the relay and each consumer send to and receive from, with the retry and dead-letter queues. RabbitMQ grants `configure`, `write` and `read` on names, so the list translates as follows:

| In the list | RabbitMQ permission |
|---|---|
| `send` to an `exchange` | `write` on that exchange |
| `send` to a `queue` | `write` on `amq.default`, the default exchange, which the adapter publishes through. A `write` on the queue has no effect here |
| `receive` from a `queue` | `read` on that queue |

`CreateMissing` also declares and binds, which needs `configure` and more; see [access control](https://www.rabbitmq.com/docs/access-control) in the RabbitMQ documentation. These permissions were taken from that page and not tested against a restricted user.

## Options

| Option | Default | Meaning |
|---|---|---|
| `Topology` | `CreateMissing` | See above |
| `QueueType` | `Quorum` | `Classic` is the other choice. Applies when the adapter declares the queue |
| `MaxMessageBytes` | 16 MiB | Declared as the largest message. A larger message fails with its size |
| `RetryDelays` | 1 s, 5 s, 30 s, 2 min, 10 min, 1 h | The steps of the retry queues |
| `DeadLetterQueue` | `true` | Keep rejected messages in `<queue>.dead`. Off: a rejected message is acknowledged and dropped, with a log line |
| `HandlerFailureDelay` | 1 second | The wait before a message is retried when the handler threw before settling |
| `MaxHeldRetry` | 20 minutes | The longest an ordered queue holds a message for a retry. Keep it below the broker's consumer acknowledgement timeout (30 minutes by default) |

## What the adapter does

- **Send.** Messages are persistent and sent with publisher confirms, in order. A failure at message `i` leaves the earlier ones sent and fails `i` and all later ones, which is what the relay expects. A send to a queue that does not exist fails with the broker's reason, not silently: the queue send is `mandatory`.
- **Receive.** Prefetch equals `MaxInFlight`, so a message never waits at the client for a free handler slot. A message is acknowledged after the consumer decides.
- **Retry.** The adapter has no per-message delay, so a retry waits in a queue `<queue>.retry.<ms>`: its messages expire after the step and return to the main queue. The delay is rounded **up** to the next step, and a delay longer than the last step waits the last step. The message is republished to the step queue and the original is acknowledged. A crash between the two duplicates the message; the inbox absorbs it. If the republish fails, the message goes back to the queue at once.
- **Reject.** A copy goes to `<queue>.dead` with the reason, the description and the settlement properties as `sinew.reject-*` headers, and the original is acknowledged. The quarantine of the message store still applies first when `QuarantineRejected` is on.
- **Ordered subscriptions.** The queue is declared with a single active consumer, and one message is in flight. A retry is held by the consumer for the delay (up to `MaxHeldRetry`) instead of going through a retry queue, because a message that left the queue would be overtaken by the ones after it. A sender accepts a queue that already exists as it is. A subscription whose ordering differs from the queue on the broker fails with a message that says they must agree, so call `KeepOrder(destination)` in a service that only sends to it. Its relay then creates the queue with a single active consumer. A queue that was already created without one has to be deleted and created again.
- **Fan-out.** An exchange destination gives each consumer its own queue, so every consumer gets every message. There is no routing key and no broker-side filtering. The broker drops a message published to an exchange that has no queue bound yet, so start the consumers, or create and bind their queues, before the first send, or [keep the event until a queue is bound](#keep-an-event-until-a-queue-is-bound).
- **Deferred messages.** A message whose settlement the host does later stays unacknowledged until the host settles it.
- **Stop.** The consumer is cancelled, handlers get the drain time, and unfinished messages return to the queue.
- **Backlog.** The receiver reports the queue's message count to `sinew.consumer.backlog`.
- **Faults.** If the broker cancels the consumer (the queue was deleted) or closes the channel for a reason that a retry cannot fix (access refused, queue not found, a precondition failed), the receiver reports a fault, and receiver supervision restarts it. A lost network connection is not a fault: the client reconnects and the consumer resumes, and a message that was in flight is delivered again. While it reconnects, a send or a new receiver fails at once and can be tried again; nothing replaces the connection under the running consumers. A connection that the application closed is a fault.
- **Routing key.** A wire profile can read the routing key a message was published with from `IncomingEnvelope.NativeRoutingKey`. A retry copy and a dead-letter copy carry it in `sinew.origin-routing-key`. A queue you bind to a topic exchange can this way receive [MQTT messages](/guide/transports/mqtt).
- **Headers.** Names starting `sinew.` are reserved and refused on send. The broker's own `x-` headers are not delivered to handlers.

## What fails at startup

| Configuration | Result |
|---|---|
| A topic template or topic patterns | `NotSupportedException` |
| A consumer mode other than competing | `NotSupportedException` |
| A name starting `amq.` | `ArgumentException` |
| A connection factory with automatic or topology recovery off | `InvalidOperationException` at registration |
| `Existing` mode and a missing queue, exchange or retry queue | `InvalidOperationException` naming it |
| `RequireBoundQueue` for a destination that is not mapped with `Exchange` | `ArgumentException` naming it |
| A subscription whose ordering differs from a queue that exists | `InvalidOperationException` that says "agree on ordering" |

## Testing

The tests start RabbitMQ in a container with the Testcontainers package and the image `rabbitmq:4.1.8`. They need a running Docker daemon; skip them with `--filter-not-trait "Category=Integration"`. The transport conformance kit passes, and these cases are specific to this adapter:

| Case | Checked |
|---|---|
| Reject | A copy in `<queue>.dead` with its reason; off: nothing kept |
| Fan-out | Two consumers each get every message |
| Exchange with no bound queue | The message is lost by default; with `RequireBoundQueue` the send fails and the event stays in the outbox until a queue is bound |
| Competing consumers | Every message handled once |
| `Existing` mode | A missing queue fails naming it; prepared queues work and nothing is declared |
| Size limit | Earlier messages sent, the rest reported failed |
| Retry | Delivery counts 1, 2, 3 across retries; the delay rounds up and clamps |
| Ordered queue | Send order held while a message is retried; mismatch refused |
| Deferred | Not redelivered while the host holds it |
| Stop with a message in flight | The message is back on the queue |
| Backlog and a deleted queue | The count is reported; the receiver reports a fault |
| Delivery limit | A message returned to the queue 30 times is not dropped by the broker |
| Connection cut | The consumer keeps receiving; a message in flight is delivered again; sending fails naming the batch, then works |
| Messages from the MQTT plugin | Topic, user properties and content type arrive; the topic survives retries and rejection and cannot be forged |
| Outbox relay and `MessageConsumer` | Delivery once, a second relay cycle sends nothing, a failing handler succeeds on the retry |

A container is one node on one machine. It does not exercise clustering, failover, TLS, memory alarms or flow control.

## Limits

| Limit | Value |
|---|---|
| Message size | 16 MiB default option, within the broker's `max_message_size` |
| Retry steps | The configured `RetryDelays`; a longer delay waits the last step |
| Ordering | One consumer per queue; one ordered subscription's messages are handled one at a time |
| Duplicate detection | None; the inbox covers it |
| Throughput, latency | Not measured |

## Related

- [Transports overview](/guide/transports/)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [ADR M17](/adr/M17-rabbitmq-transport)
