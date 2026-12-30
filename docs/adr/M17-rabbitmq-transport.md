---
title: "M17: RabbitMQ transport"
description: Decision on the RabbitMQ transport, its topology modes, retry queues, dead-letter queue, ordering and failure handling.
type: design
area: transports
verified: 89eed6c
---

# M17: RabbitMQ transport

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a RabbitMQ 4.1.8 container (the transport conformance kit, behaviour tests, a cut connection, an outbox-to-consumer run). Not verified: a clustered or managed broker, TLS, a federated or shoveled topology. Not built: stream queues, broker-side filtering, claim check, Native AOT.
:::

**Status:** Accepted by the product owner on 2026-12-10 as part of 1.0 (adopters asked for it) · **Scope:** `src/Transports/Sinew.Transport.RabbitMq`, tests under `tests/Sinew.Transport.RabbitMq.Tests`

## Context

RabbitMQ is the broker many existing MassTransit and Mediator.Net services already run on. Without a transport, a team on RabbitMQ had to change broker and code at the same time to adopt Sinew. The invariant of the other adapters applies: **the adapter never claims more than the broker does, and a configuration that needs more fails when the sender or receiver is created.**

## Decisions

### 1. Client library and protocol

`RabbitMQ.Client` 7.3.0 (Apache-2.0 and MPL-2.0), AMQP 0-9-1, with its automatic connection and topology recovery. The registration refuses a connection factory with either switched off, because the receiver relies on recovery to resume. One lazily opened connection is shared by the transport; each sender and receiver has its own channel.

Alternatives rejected: a custom AMQP client (large, no advantage); AMQP 1.0 (the Service Bus transport already covers that, and RabbitMQ's 0-9-1 path is the one the ecosystem uses).

### 2. Destinations and topology

A destination is a durable queue. A destination mapped with `options.Exchange(...)` is a fan-out exchange, and each consumer gets its own queue named `exchange.consumer`, or a name given with `Subscription(...)`. Only competing consumers are supported; topic templates, topic patterns and other consumer modes are refused before any connection is opened. Names starting `amq.` are refused.

| Mode | Behaviour |
|---|---|
| `CreateMissing` (default) | Declares what is missing, with the settings in the options. An existing queue with other arguments makes the broker refuse, and the error names the queue. |
| `Existing` | Declares nothing. At receiver creation each queue and each retry queue is checked passively, and a missing one fails naming the entity. |
| `ExistingUnchecked` | No check. A missing queue shows at the first send or receive. |

Queues are quorum queues by default (`RabbitMqQueueType.Classic` is available), with `x-delivery-limit=-1`. Without that argument the broker drops a message after 20 returns to the queue, silently, which would bypass Sinew's own failure policy; a test returns a message 30 times and fails when the argument is removed.

### 3. Mapping to the SPI

| SPI | RabbitMQ |
|---|---|
| Send | Persistent message, publisher confirms, one channel serialized per sender. A queue send sets `mandatory`; an exchange send does not, because a fan-out with no bound queue is legal, unless `RequireBoundQueue` names the destination ([addendum](#addendum-2026-12-30-an-exchange-with-no-bound-queue)). |
| `OutgoingEnvelope.MessageId`, `Headers` | `MessageId` and headers, text. Names starting `sinew.` are reserved and refused on send. The client's own `x-` headers are not mapped back. |
| Batch send | Sequential publish with a confirm for each; the first failure at index i reports indexes i onward (the prefix rule). |
| `Complete` | Ack. |
| `Reject` | A copy goes to `<queue>.dead` with `sinew.reject-reason`, `sinew.reject-description` and the settlement properties as headers, then ack. With `DeadLetterQueue = false` the message is acked and dropped with a log line. |
| `RetryLater` | See 4. |
| `Deferred` | The message stays unacknowledged until the host settles it. |
| Delivery count | `sinew.redeliveries` plus the broker's `x-delivery-count` (or one for a redelivered message) plus one. |

### 4. Retry delay: TTL queues

RabbitMQ has no per-message delay for a queue. Options:

| # | Option | Verdict |
|---|---|---|
| A | Nack and requeue | Rejected: redelivery is immediate, so a poison message spins. |
| B | The delayed-message plugin | Rejected: a plugin the adopter's broker may not have, and it is not supported on managed brokers. |
| C | Retry queues `<queue>.retry.<ms>` with `x-message-ttl`, dead-lettering back to the queue | **Used.** The receiver publishes a copy to the step queue, with `sinew.redeliveries` and `sinew.origin-message-id`, and acks the original. |

The steps are 1 s, 5 s, 30 s, 2 min, 10 min and 1 h (`RetryDelays` changes them). A delay is rounded **up** to the next step, and a delay longer than the last step waits the last step. The queues are declared up front with the main queue, so that a topology created by this mode is complete for `Existing` mode. A failed republish falls back to a nack with requeue. A crash between the republish and the ack duplicates the message, and the inbox absorbs it.

Consequence: the transport declares `NativeDelayedDelivery = false`. The relay sends only due rows, so nothing in 1.0 needs more.

### 5. Ordering

An ordered route or subscription declares the queue with `x-single-active-consumer=true` and one message in flight, and the transport declares `OrderingModel.SingleActiveConsumer` and `PerKeyOrderingAcrossConsumers = false`. A message that must wait is held by the consumer, unacknowledged (up to `MaxHeldRetry`, 20 minutes by default, then returned), instead of going through a retry queue, because a message that left the queue would be overtaken by the ones after it. A route and a subscription that disagree about ordering make the broker refuse the declaration, and the error says "agree on ordering".

The conformance kit requires a transport either to refuse an ordered subscription or to deliver in send order; this one delivers in order.

### 6. Failure handling

- A sink that throws is retried after `HandlerFailureDelay` (1 s by default), as after a crash.
- The receiver reports `Faulted` when the broker cancels the consumer and the client does not register it again within three seconds (a deleted queue), or when the channel is closed by the broker with reply code 311, 312, 313, 403, 404, 405 or 406. A cut connection is not a fault: the client reconnects and the consumer registers again, and a message in flight is redelivered by the broker.
- A settle on a channel that is gone is logged and counted in `sinew.consumer.lease.lost`, not thrown, as the other transports do.
- Stopping cancels the consumer, waits for the messages in flight up to the drain time, and returns the rest with a nack and requeue.

### 7. Capabilities declared

Settlement per message; no native deduplication; no native delayed delivery; native dead-letter when `DeadLetterQueue` is on; no lease renewal (the broker holds an unacknowledged message until the channel closes, with the consumer acknowledgement timeout of 30 minutes by default, which is why `MaxHeldRetry` stays below it); `MaxMessageBytes` from an option (16 MiB default; the broker's own limit is higher and configurable); no broker-side filtering.

## Addendum 2026-12-24: the routing key and MQTT

**Status:** Implemented; not yet reviewed by the product owner.

**The question.** Devices speak MQTT. The architecture document defers an MQTT adapter until a team needs it. Should there be one now?

| Option | For | Against |
|---|---|---|
| **A. Read MQTT through a broker's bridge (chosen)** | Retries, delivery counts and dead letters come from the queue; no new package | Needs a broker with a bridge; receive only |
| B. An MQTT transport package | One broker less when an MQTT broker is all there is | An MQTT 5 broker resends only when the client reconnects, and treats a negative acknowledgement as delivered. The package would hold retries, delays and dead letters itself. Many devices send no message ID. A third-party client becomes a shipped dependency |

**What was missing for A.** The adapter dropped the routing key, which carries the MQTT topic and so the device. `IncomingEnvelope.NativeRoutingKey` holds it now. A delayed retry leaves through one queue and comes back through another, so the copy carries the first routing key in `sinew.origin-routing-key`.

**Invariant: a publisher cannot choose the routing key a consumer sees, other than by publishing with it.** The MQTT plugin turns user properties into headers, so a device can send that header itself. The adapter believes it only on a message from the default exchange, where its retry copies arrive and which an MQTT client cannot publish to, and it overwrites it on every copy it makes. An AMQP client that may write to the default exchange can set it; such a client can already send anything to the queue.

**Revisit when** an adopter has only an MQTT broker and cannot bridge it, a service must send commands to devices with the outbox guarantee (a send-only adapter avoids most of the points against B), or an edge gateway with a local store is built.

## Addendum 2026-12-30: an exchange with no bound queue

**Status:** Accepted by the product owner on 2026-12-31, including the per-exchange scope (option A); implemented. The owner asked for the option on 2026-12-30.

**The question.** A reader of the code pointed out that the broker confirms and drops an event sent to an exchange with no bound queue, so the outbox marks a lost event as sent. A test confirms it. The `mandatory` flag makes the broker return the message, and the send fails. Where is it set?

| Option | For | Against |
|---|---|---|
| **A. Per exchange, off by default (chosen)** | Whether an event may have no consumer is a fact about the event. One service can send both kinds | An owner has to know the option exists |
| B. For the whole transport | One line | One event with no consumer blocks its outbox shard until somebody binds a queue, so a service with a single optional event cannot turn it on |
| C. Both, with the exchange overriding the transport | Short for a service whose events all need a consumer | Two settings and a precedence rule for one flag. It can be added later without a breaking change; it cannot be removed |
| D. Always on | No event is lost this way | Breaks 1.0 behaviour, and an event with no consumer is legal |

**Invariant: an event for an exchange that requires a bound queue is marked sent only after the broker has put it in at least one queue.** The flag says nothing about which queues, so a second consumer that has not bound its queue still misses the event.

`RequireBoundQueue(destination)` is a method of its own because an optional parameter on `Exchange` would break binary compatibility with 1.0. A name that is not mapped to an exchange is refused, so a typing error does not switch the protection off silently.

**Revisit when** adopters repeat the call for every exchange (then add C), or need a send to wait for a named set of consumers.

## Not verified

A cluster failover, a node restart in the middle of a send, TLS and client certificates, the consumer acknowledgement timeout, and a broker older than 4.0. The package does not claim Native AOT.
