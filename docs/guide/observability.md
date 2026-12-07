# Observability

Sinew emits OpenTelemetry traces, metrics and logs for every dispatch, every outbox message and every consumed message, following the OpenTelemetry messaging semantic conventions where they apply. It also registers health checks per transport and store. This page shows how to wire it up, what to sample, what never gets logged, which alerts to start with, and what to do when they fire.

## Quick start

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddSinewInstrumentation().AddOtlpExporter())
    .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddSinewInstrumentation().AddOtlpExporter())
    .WithLogging(l => l.AddOtlpExporter());

builder.Services.AddHealthChecks().AddSinew();

var app = builder.Build();
app.MapHealthChecks("/health/live",  new() { Predicate = c => c.Tags.Contains("live") });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
```

`AddSinewInstrumentation()` subscribes to the `Sinew` `ActivitySource` and `Meter`. It is not built yet: today call `AddSource("Sinew")` on the tracer and `AddMeter("Sinew")` on the meter provider, as the [Aspire shop sample](/guide/samples/aspire-shop) does. `AddHealthChecks().AddSinew()` is not built either; the sample registers `OutboxRelayHealthCheck`, `MessageStoreHealthCheck` and `ReceiversHealthCheck` one by one. With Aspire's service defaults, telemetry goes to the Aspire dashboard with no extra code; see [hosting](/guide/hosting).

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

`AddHealthChecks().AddSinew()` registers one check per component:

| Check | Tags | Unhealthy when | Degraded when |
|---|---|---|---|
| `sinew.store` | `ready` | The store cannot be reached | Connection pool exhausted |
| `sinew.transport.{name}` | `ready` | The transport cannot connect | A listener is paused or its circuit is open |
| `sinew.relay` | `ready` | — | `sinew.outbox.oldest_age` above `Health:OutboxAgeDegraded` (60 s) |
| `sinew.consumers` | `ready` | — | A key is parked or a listener is stopped |
| `sinew.startup` | `live`, `ready` | Startup validation failed | — |

Built today: `AddCheck<OutboxRelayHealthCheck>` and `AddCheck<MessageStoreHealthCheck>`, registered by hand ([consumer host](/guide/messaging/consumer-host#health-checks)). The relay check is unhealthy before the first cycle, after failed cycles and when stalled, and degraded while a shard backs off. It does not read `sinew.outbox.oldest_age`, which is not built. `AddSinew()` for health checks and the other checks above are not built.

Only `sinew.startup` carries the `live` tag. A broker outage should take the instance out of the load balancer (readiness), not restart it in a loop (liveness): restarting does not fix the broker, and committed messages wait safely in the outbox.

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

The test host records telemetry when you add an in-memory exporter, so you can assert that a route emits the span or metric you rely on in dashboards:

```csharp
var spans = new List<Activity>();
await using var host = await TestHost.StartAsync(s => s
    .AddOrdersModule()
    .AddOpenTelemetry().WithTracing(t => t.AddSinewInstrumentation().AddInMemoryExporter(spans)));

await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
Assert.Contains(spans, s => s.DisplayName == "dispatch Shop.Orders.PlaceOrder");
```

## Related

- [Metrics reference](/reference/metrics)
- [Diagnostics CLI](/guide/diagnostics)
- [Quarantine](/guide/durability/quarantine)
- [Encryption and classification](/guide/security/encryption)
- [Hosting with Aspire](/guide/hosting)
