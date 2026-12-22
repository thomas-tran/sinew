---
title: "M3: The consumer host"
description: Decision on the hosted relay, receivers and maintenance and on delivery to event handlers.
type: design
area: messaging
verified: 0e051d9
---

# M3: The consumer host

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory transport and PostgreSQL 17.6. Not verified: any real broker, load. Not built: weighted fair queueing across tenants.
:::

**Status:** Accepted by the product owner on 2026-12-06; implemented · **Roadmap:** 0.2, 0.7 · **Scope:** `Sinew.Messaging` (hosting, relay runner, consumer, telemetry) and two small additions in `Sinew`

## Context

After stage 1 and ADR M1, a service could stage integration events and a caller could run `OutboxRelay.RunAsync` and a `MessageConsumer` by hand. Nothing started them with the application, nothing drained them on shutdown, and a handler written as `IEventHandler<T>` for an integration event was never called (ADR M1 records that gap). Tracing and health checks were designed and not built.

## Decisions

### 1. Hosted services on the Microsoft hosting abstractions

`Sinew.Messaging` references `Microsoft.Extensions.Hosting.Abstractions` and `Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions` (MIT, Microsoft). The services are internal classes registered as `IHostedService`: maintenance, relay and receivers, in that order, so the stop order is the reverse. Receivers drain first; the relay then runs a last cycle that sends what the drain staged.

Alternative not taken: `BackgroundService`. Its `StopAsync` cancels `ExecuteAsync` straight away, which cannot express "finish the cycle, then abort after a timeout".

### 2. Minimal public surface

Added to `SinewMessagingBuilder`: `Subscribe(destination, consumer, configure?)` and `UseHost(configure?)`. New option classes: `SubscriptionOptions`, `MessagingHostOptions`. New public types: `OutboxRelayHealthCheck`, `MessageStoreHealthCheck`. Everything else (hosted services, delivery, subscription registration, `RelayStatus`) is internal. There is no public hook interface yet: the lifecycle hooks and a mode without a store transaction that the product owner plans (SG-09 to SG-11) can be added as new optional members without changing what exists.

`UseHost()` is opt-in. Without it the registration is what it was, so existing applications and tests that drive the relay themselves are unchanged.

### 3. Subscriptions deliver to `IEventHandler<T>` through the generated route

A subscription builds a `MessageConsumer` for its consumer name and, for each registered contract of its destination that has event routes, registers a boxed handler. The handler opens a DI scope, sets a `Workload` caller named `consumer:{name}`, makes the consumer's store transaction current in the scope's `StoreTransactionAccessor`, and calls an internal `ILocalEventDelivery` that `Dispatcher` implements. The dispatcher's existing publish switch (no handler, one, many) runs on the boxed event through the route the generator emitted, so there is no reflection or type lookup per message. The only dynamic step is one `Type` to route lookup when the consumer starts.

`Sinew` changed in three places: the internal `ILocalEventDelivery` interface and its registration, a refactor of `Dispatcher.PublishAsync` into a generic local publish plus the boxed entry, and an internal accessor for the `ActivitySource`. No public API of `Sinew` changed.

The envelope user is not the handler's caller: the envelope's identity fields are for audit, and taking access decisions from a field a sender can set would let it pick its own privileges. Access denial and quarantine of messages the caller may not receive are roadmap 0.3.

### 4. The consumer name is the inbox key and must be unique

The inbox records a message once per consumer name. `Subscribe` throws on a repeated name, with a message that says why.

### 5. Graceful stop and abort are two tokens

`OutboxRelay.RunLoopAsync(stop, abort)`: `stop` ends the loop after the cycle in progress and one final cycle, `abort` cancels in-flight work. `RunAsync(ct)` keeps its meaning (one token for both). The relay service cancels `abort` when `ShutdownTimeout` or the host's stop token expires. Leases are released in a `finally`, but not when the process dies, which the test models with a store whose release no-ops.

Receivers stop with `DrainOptions(ShutdownTimeout, RetryUnfinished: true)`; handlers still running afterwards are cancelled and their messages return to the broker.

### 6. Takeover is the lease mechanism already built

A second instance takes the shards over when the lease lapses (crash) or at once after a release (graceful stop). The kill-and-restart test checks that the claimed rows are sent again with the same message ID and that the inbox runs the handler once. The window is the lease lifetime; shortening it trades takeover time for lease renewal load.

### 7. Trace context travels in envelope headers; no format change

`PublishAsync` starts a `create {destination}` span and adds `traceparent` (and `tracestate`) to the envelope's propagated headers. When Sinew has no listener, the current activity of the caller is carried instead, so a trace started elsewhere is not cut. The relay starts a `send {destination}` span per batch, with links (not a parent) to each message's `create` span, because one batch holds many traces. The consumer starts `process {contract name}` as a child of the carried context. A message without a context starts a new trace. Handler exceptions set the span status to error and record the exception; cancellation does not.

The span name uses the contract name where the design says the destination. The contract name says what the message is, and one destination can carry several contracts.

The envelope format and the store SPI did not change.

### 8. Metrics added

`sinew.relay.resent`, `sinew.relay.batch.size`, `sinew.relay.send.duration`, `sinew.relay.latency`, `sinew.consumer.duration`. Tags use strings for consumer and destination, and no metric tag carries a message or correlation ID (guidance for opaque string IDs).

### 9. Health checks

The relay check uses an internal status snapshot the relay maintains (last completed cycle, consecutive failures, leases held, shards backing off). The store check opens and rolls back a transaction. Rules are listed in the [guide](/guide/messaging/consumer-host#health-checks).

## Addendum 2026-12-23: sagas and recurring schedules in the host

Proposed by the implementer, not yet reviewed by the product owner.

- **Sagas are subscribed with `SubscribeSagas`, several per subscription.** A queue has one consumer, and a consumer rejects the timeout of a saga it does not have, so sagas that share a queue must share a consumer. One `AddSaga` call per consumer could not express that.
- **A saga timeout sent to a destination the subscription does not read fails the start.** The instance would otherwise wait forever for a timeout that another consumer rejects. A topology that forwards timeouts from another queue has to wire the saga by hand.
- **A saga subscription handles only saga messages.** Mixing event handlers into it would leave two handlers for one type.
- **`RunRecurring` is off by default.** An application on `1.0.0` that runs the scheduler itself would otherwise get a second loop. Two loops are safe, because an occurrence is staged once, but the change would be unasked.

## Consequences

- A service gets relay, consumers and drain with `Subscribe` and `UseHost`, on any generic host.
- Maintenance purges saga tombstones. The store SPI has no retention operation for inbox and outbox rows, so those grow until one is added; this is a store SPI change and was not made here.
- The relay check cannot see backlog size or age. A relay that runs but cannot keep up looks healthy.
- If the idle poll interval is configured longer than the lease lifetime, the check reports a stalled relay while idle.
- Processing time of a handler is bounded by `ShutdownTimeout` on stop. A message cancelled at that point is redelivered, so handlers must tolerate being run again; the inbox covers it only when the transaction rolled back, which cancellation guarantees.

## Not decided here

Sagas as subscriptions, partitioned processing, a restart policy for a failed receiver, `messaging.system` tags, settle and saga spans, backlog and age gauges, retention of inbox and outbox rows, and a real broker transport.
