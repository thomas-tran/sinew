# Observability

Sinew emits OpenTelemetry traces, metrics and logs for every dispatch, every outbox message and every consumed message, following the OpenTelemetry messaging semantic conventions where they apply. It also provides health check classes for the relay, the store and the receivers. This page shows how to wire it up, what to sample, what never gets logged, which alerts to start with, and what to do when they fire.

## Quick start

Two subscriptions and a few health check registrations are all there is. Sinew has one `ActivitySource` and one `Meter`, both named `Sinew`, and no call that subscribes to them for you. Add them to the OpenTelemetry providers yourself:

<<< @/../samples/AspireShop/AspireShop.ServiceDefaults/ServiceDefaultsExtensions.cs#service-defaults{csharp}

`AddSource("Sinew")` is the tracer subscription and `AddMeter("Sinew")` the meter subscription. The same file maps the readiness and liveness endpoints, and the shared messaging setup of the [Aspire shop sample](/guide/samples/aspire-shop) registers the Sinew health checks one by one and runs the consumer host with `UseHost`:

<<< @/../samples/AspireShop/AspireShop.Common/ShopInfrastructure.cs#add-shop-messaging{csharp}

With Aspire's service defaults the telemetry goes to the Aspire dashboard with no extra code; see [hosting](/guide/hosting).

::: warning Not built
`AddSinewInstrumentation()` and `AddHealthChecks().AddSinew()` do not exist. See [health checks](#health-checks) for what is built.
:::

## How it works

- Telemetry is pipeline stage 1. When no listener is attached (`ActivitySource.HasListeners()` is false) it is skipped entirely, so an uninstrumented test host pays nothing.
- Logging uses `LoggerMessage` source generation, so disabled log levels cost a branch.
- Metric tags are bounded: route IDs, caller kinds, outcomes, transports and destinations come from the manifest, never from message content. Tenant tags go through a top-N guard.
- Trace context travels in each transport's native W3C `traceparent` header, so a trace follows `POST /orders` through the outbox, Kafka, Inventory and back to the checkout saga.

## Traces

| Span | Kind | When | Key attributes |
|---|---|---|---|
| `dispatch {route}` | Internal | Each in-process dispatch (sampled per route) | `sinew.route`, `sinew.message.kind`, `sinew.caller.kind`, `sinew.outcome` |
| `create {destination}` | Producer | A message is staged in the outbox | `messaging.system`, `messaging.destination.name`, `messaging.message.id`, `messaging.message.conversation_id`, `sinew.business_key.*`, `sinew.producer`, `messaging.operation.type = create` |
| `publish {destination}` | Producer | A message is sent by a [direct publish](/guide/messaging/direct-publish), with no outbox | The tags of `create`, with `messaging.operation.type = publish` |
| `send {destination}` | Producer | The relay sends a batch; links to each `create` span | `messaging.batch.message_count`, `messaging.operation.type = send` |
| `process {contract}` | Consumer | A consumer handles a message; parent from `traceparent`. Emitted by the consumer host. The name is the contract name, not the destination | `messaging.consumer.group.name`, `messaging.message.id`, `messaging.message.conversation_id`, `sinew.business_key.*`, `sinew.producer`, `sinew.attempt` (the delivery count), `sinew.outcome` |
| `settle {destination}` | Client | Complete, retry-later or reject with the broker. Started by the transport; built for in-memory and Storage Queues ([details](/guide/messaging/telemetry#settle-and-saga-spans)) | `messaging.operation.type = settle`, `sinew.settlement` |
| `saga {saga}` | Internal | A saga step, one per attempt ([details](/guide/messaging/telemetry#settle-and-saga-spans)) | `sinew.saga`, `sinew.saga.correlation_id`, `sinew.saga.trigger`, `sinew.saga.outcome` |

What the messaging spans carry, where the trace context travels on the broker (and how to rename that property), and the log scope of a handler are on the [messaging telemetry](/guide/messaging/telemetry) page.

Exceptions are recorded as span events with `error.type`. Denials, shed requests and validation failures set `sinew.outcome` but are not span errors, because they are expected results.

Messages consumed in batches create one `process` span per batch with span links to each message's producer context, as the messaging conventions recommend.

## Sampling

Tracing every dispatch at T3 would cost more than the dispatch. Sampling is per route, decided at the root:

| Key | Default | Meaning |
|---|---|---|
| `Telemetry:SampleRatio` | 1.0 at T1–T2, 0.1 at T3, 0.01 at T4 | Default head-sampling ratio for routes |
| `Telemetry:Routes:{route}:SampleRatio` | inherits | Per-route override, for example `1.0` for `Shop.Orders.PlaceOrder` |
| `Telemetry:AlwaysSampleFailures` | `true` | Failed dispatches start a trace even when not sampled (from the point of failure) |

```json
{
  "Sinew": {
    "Telemetry": {
      "SampleRatio": 0.1,
      "Routes": {
        "Shop.Orders.PlaceOrder": { "SampleRatio": 1.0 },
        "storefront.product-viewed": { "SampleRatio": 0.001 }
      }
    }
  }
}
```

Consumers respect the producer's sampling decision in `traceparent`, so a sampled order is traced end to end. For "keep every slow or failed trace" use tail sampling in the OpenTelemetry Collector; head sampling in the service keeps the export volume manageable.

Metrics are never sampled.

## Metrics

All framework metrics are prefixed `sinew.`; transport operations also emit the standard `messaging.*` metrics. The [metrics reference](/reference/metrics) lists every instrument with units and tags. The ones you will look at first:

| Metric | Unit | Tells you |
|---|---|---|
| `sinew.dispatch.duration` | s | Latency and outcome per route |
| `sinew.admission.rejected` | {request} | Shed and rate-limited requests by priority and reason |
| `sinew.outbox.oldest_age` | s | How far behind the relay is |
| `sinew.consumer.lag` | {message} | How far behind a consumer is |
| `messaging.process.duration` | s | Handler time per destination |
| `sinew.duplicates` | {message} | Duplicates caught, per idempotency layer |
| `sinew.quarantine.added` | {message} | New quarantined messages, by reason |
| `sinew.ordering.parked_keys` | {key} | Keys blocked behind a failing message |
| `sinew.saga.timeouts` | {saga} | Sagas that timed out and compensated |

## Logs

Logs use stable event IDs per category (`Sinew.Dispatch`, `Sinew.Relay`, `Sinew.Consumer`, `Sinew.Saga`, `Sinew.Audit`, `Sinew.Startup`) so you can alert on an event ID rather than a message string. Every log entry inside a dispatch carries the trace ID, route and message ID.

## Audited properties and redaction

By default **no message property values** are written to logs, spans or audit records: only the route, message ID, correlation ID, tenant and outcome. To include a value, mark the property:

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey, Audited] Guid OrderId,
    [property: Audited] Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    [property: Audited] decimal Total) : IIntegrationEvent;
```

`[Audited]` properties appear as `sinew.message.<name>` span attributes and in log and audit scopes. If a property is also `[PersonalData]`, its value passes through the redactor registered for that classification first (erasing by default). Redaction by classification is planned, not built; see [encryption](/guide/security/encryption).

Audit records are separate from diagnostic logs. They are written for `AsSystem` and `ForTenant` elevation, `Discard` error actions, quarantine replay and discard, recurring-message operator actions, access denials and every AI tool call. They go to `IAuditSink`, which by default logs to `Sinew.Audit`; implement it to send them to your SIEM.

## Health checks

Three checks are built. Register each with `AddCheck<T>` (the sample uses the names `outbox-relay`, `message-store` and `receivers`); there is no single call that registers them all. The behaviour of each is described on the [consumer host](/guide/messaging/consumer-host#health-checks) page.

| Class | Unhealthy when | Degraded when |
|---|---|---|
| `OutboxRelayHealthCheck` | No cycle has completed yet, the last cycles failed, or none completed within the lease lifetime | A shard backs off after a failed send |
| `MessageStoreHealthCheck` | A transaction cannot be opened | Never |
| `ReceiversHealthCheck` | A receiver waits to be replaced after its delivery loop died | Never |

The relay check does not read `sinew.outbox.oldest_age`, which is not built. A failing check does not attach an exception to its result, so a response writer cannot print one; see [failure behaviour](/guide/operations/failure-behaviour).

::: warning Planned, not built
These checks have no implementation: `sinew.transport.{name}` (transport cannot connect, listener paused or circuit open), `sinew.consumers` (a key is parked), `sinew.startup` (startup validation failed), a degraded state on the store check for an exhausted connection pool, and the `Health:OutboxAgeDegraded` threshold on the relay check. No check carries a `ready` or `live` tag unless you add one at registration, as the sample does for its `self` liveness check.
:::

Keep liveness separate from readiness. A broker outage should take the instance out of the load balancer (readiness), not restart it in a loop (liveness): restarting does not fix the broker, and committed messages wait safely in the outbox. The sample tags only its own `self` check as `live`, so the Sinew checks affect readiness only.

## Alert starter set

Start with these. Thresholds are starting points for a T2 service; tune them from your own baseline. Prometheus names follow the OpenTelemetry-to-Prometheus conversion (dots to underscores, unit suffix).

| Alert | Condition (starting point) | Severity |
|---|---|---|
| Outbox falling behind | `sinew_outbox_oldest_age_seconds > 60` for 5 min | Page |
| Consumer lag | `sinew_consumer_lag > 10000` and growing for 10 min | Page |
| Shedding critical routes | `rate(sinew_admission_rejected_total{sinew_priority="critical"}[5m]) > 0` | Page |
| Quarantine growth | `increase(sinew_quarantine_added_total[15m]) > 50` | Ticket; page if `reason="IdConflict"` |
| Saga timeouts | Saga timeout rate above 2% of started sagas over 15 min | Ticket |
| Parked keys | `sinew_ordering_parked_keys > 0` for 10 min | Ticket |
| Lease losses | `increase(sinew_consumer_lease_lost_total[10m]) > 5` | Ticket |
| CDC slot retention | `sinew_cdc_retained_bytes` above 50% of `max_slot_wal_keep_size` | Page |

## Runbook

| Symptom | Likely cause | Check | Next action |
|---|---|---|---|
| Outbox backlog growing | Broker down, relay stopped, slow claims | `sinew.outbox.oldest_age`, relay logs, `sinew.relay.lease.lost` | Restore the broker; scale relay shards or switch to CDC |
| Consumer lag on one partition | Hot key | `sinew.ordering.key_skew` | Bucket the key's data; check key-parallel settings |
| Stock reserved twice | Handler wrote outside the dedupe transaction (other database or external call) | Handler code; `sinew.duplicates` | Use the same unit of work; pass `IMessageContext.IdempotencyKey` downstream |
| Orders stuck in Stock reserved | Payment gateway down, saga waiting | `sinew.listener.state`, `sinew.saga.timeouts` | Restore the gateway; timeouts compensate automatically |
| Redelivery loop on one message | Handler longer than lock or poll interval | `sinew.consumer.lease.lost` | Raise lock duration, batch, or move work out of the handler |
| Messages out of order | No `[OrderingKey]`, or the transport lacks ordering | Startup capability report | Add the key; use partitions or sessions |
| `PlaceOrder` returns 503 at normal load | Concurrency limit too low or a slow dependency | `sinew.admission.limit`, dependency latency | Fix the dependency; then tune limits |
| Host refuses to start | A route needs a capability the transport lacks | Startup error text | Change the transport or relax the requirement |
| Background job denied | No caller context set | Logs: caller kind | Use `CallerContext.System(...)` |
| Quarantine spikes after a deploy | New contract version emitted before readers updated | `sinew.quarantine.added` by reason | Deploy readers first, then replay |
| Key parked for a long time | Poison message on an ordered route | `sinew.ordering.parked_keys`, quarantine | Fix and replay, or skip the message deliberately |
| CDC lag rising, broker healthy | Relay cannot keep up with one slot | `sinew.cdc.lag` | Shard the outbox across more databases |

## Testing

To assert that a route emits the span or metric a dashboard relies on, attach an `ActivityListener` for the source `Sinew` or a `MeterListener` for the meter `Sinew` in the test and read what they record. `Sinew.Testing` has no helper for this, and there is no in-memory exporter integration to show here. The [telemetry](/guide/messaging/telemetry) page lists the span tags and log scope a test can check.

## Related

- [Metrics reference](/reference/metrics)
- [Diagnostics CLI](/guide/diagnostics)
- [Quarantine](/guide/durability/quarantine)
- [Encryption and classification](/guide/security/encryption)
- [Hosting with Aspire](/guide/hosting)
