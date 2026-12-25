---
title: Observability
description: The traces, metrics, health checks and alerts Sinew provides today, with names checked against the code, and a runbook per failure.
type: operations
area: operations
verified: 5457b84
---

# Observability

::: info Status
Built. Tested on .NET 10 and .NET 11: one `ActivitySource` and one `Meter`, both named `Sinew`, the spans and metrics below, and three health check classes. Verified against: unit and host tests, and the [Aspire shop sample](/guide/samples/aspire-shop) run locally. Not verified: any exporter backend, the Aspire dashboard pages, a real broker. Not built: `AddSinewInstrumentation()`, `AddHealthChecks().AddSinew()`, trace sampling settings (`Telemetry:*`), `[Audited]` properties, `IAuditSink`, admission and CDC metrics, `sinew.consumer.lag`, `sinew.ordering.*`, `sinew.listener.state`.
:::

Sinew emits OpenTelemetry traces and metrics for every dispatch, outbox message and consumed message, and has health check classes for the relay, the store and the receivers. You subscribe to the source and meter yourself. This page lists what exists, what to alert on, and what to do when an alert fires.

## Signals to watch

### Wiring

`AddSource("Sinew")` subscribes the tracer and `AddMeter("Sinew")` the meter:

<<< @/../samples/AspireShop/AspireShop.ServiceDefaults/ServiceDefaultsExtensions.cs#service-defaults{csharp}

The shared messaging setup of the sample registers the health checks and runs the consumer host:

<<< @/../samples/AspireShop/AspireShop.Common/ShopInfrastructure.cs#add-shop-messaging{csharp}

When no listener is attached, dispatch telemetry is skipped (`ActivitySource.HasListeners()` is false). Log messages use `LoggerMessage` source generation.

### Traces

| Span | Kind | When | Main tags |
|---|---|---|---|
| `dispatch {route}` | Internal | Each dispatch | `sinew.route`, `sinew.outcome` |
| `create {destination}` | Producer | A message is staged in the outbox | `messaging.operation.type=create`, `messaging.destination.name`, `messaging.message.id`, `sinew.producer`, `messaging.message.conversation_id`, `sinew.business_key.name`, `sinew.business_key.value` |
| `publish {destination}` | Producer | A direct publish | as `create`, with `publish` |
| `send {destination}` | Producer | The relay sends a batch; links to each `create` span | `messaging.operation.type=send`, `messaging.batch.message_count` |
| `process {contract}` | Consumer | A consumer handles a message, or a batch (one span with links) | `messaging.operation.type=process`, `messaging.consumer.group.name`, `sinew.attempt` |
| `settle {destination}` | Client | A transport settles a message; in-memory and Storage Queues start it | `messaging.operation.type=settle`, `sinew.settlement` |
| `saga {saga}` | Internal | One saga attempt | `sinew.saga`, `sinew.saga.correlation_id`, `sinew.saga.trigger`, `sinew.attempt` |

Trace context travels in the message headers; see [Messaging telemetry](/guide/messaging/telemetry). No message property value is written to a span unless a feature documents it.

### Metrics

Every metric is on the meter `Sinew`. Names, instruments, units, tags and what each one means are in the [metrics reference](/reference/metrics), which is checked against the instruments registered in code. This page does not repeat that table. Alerts built on them are in [Suggested alerts](#suggested-alerts) below.

### Health checks

Register each with `AddCheck<T>`; no single call registers them all.

| Class | Unhealthy when | Degraded when |
|---|---|---|
| `OutboxRelayHealthCheck` | No cycle has completed yet, the last cycles failed, a shard is blocked by a row it cannot prepare, or none completed within the lease lifetime | A shard backs off after a failed send |
| `MessageStoreHealthCheck` | A transaction cannot be opened | Never |
| `ReceiversHealthCheck` | A receiver waits to be replaced after its delivery loop died | A circuit breaker paused a receiver |

Keep liveness separate from readiness: a broker outage should take an instance out of rotation, not restart it. Details: [Consumer host](/guide/messaging/consumer-host#health-checks) and [Failure behaviour](/guide/operations/failure-behaviour).

### Logs

Categories and event IDs are defined with the messaging code; see [Messaging telemetry](/guide/messaging/telemetry) for the log scope of a handler. The category `Sinew.Audit` has one event, ID 3 at Information: a [system scope](/guide/security/access#background-jobs) was created, with its reason. Events that matter for security are listed on the [OWASP page](/guide/security/owasp-top-10#a09-security-logging-and-alerting-failures). Secrets and payloads are not logged; `NoSecretsInTelemetryTests` and the connection-secret tests cover this.

## Suggested alerts

Starting points; tune them from your own baseline. Prometheus names follow the OpenTelemetry conversion (dots to underscores, unit suffix).

| Alert | Condition | Why it matters | Severity |
|---|---|---|---|
| Outbox falling behind | `sinew_outbox_oldest_age_seconds > 60` for 5 minutes | Committed messages are not leaving | Page |
| Blocked shard | `sinew_relay_shards_failing > 0` for 5 minutes | A row the relay cannot prepare blocks its shard | Page |
| Parked outbox row | `increase(sinew_relay_rows_quarantined_total[15m]) > 0` | A message was not sent, and its key continues without it. Only with the outbox quarantine on | Page |
| Stalled relay | `sinew_relay_cycle_age_seconds` above the lease lifetime | No relay is cycling | Page |
| Receiver down | `sinew_receiver_running == 0` for 2 minutes | A consumer delivers nothing | Page |
| Consumer backlog | `sinew_consumer_backlog` growing for 10 minutes | Consumers are behind (Storage Queues and RabbitMQ only) | Ticket |
| Quarantine growth | `increase(sinew_quarantine_added_total[15m]) > 50` | Poison messages | Ticket |
| Lock losses | `increase(sinew_consumer_lease_lost_total[10m]) > 5` | Handlers outlast the lock | Ticket |
| Receiver restarts | `increase(sinew_receiver_restarts_total[15m]) > 0` | A delivery loop died | Ticket |

## Runbooks

### Outbox backlog growing

- **Symptom:** `sinew.outbox.oldest_age` rising.
- **Cause:** broker unavailable, relay stopped, or a blocked shard.
- **Check:** `sinew.relay.cycle.age`, `sinew.relay.shards.failing`, `sinew.relay.lease.lost`, relay logs.
- **Fix:** restore the broker or start a relay; for a blocked shard follow [the outbox runbook](/guide/operations/outbox-runbook).
- **Confirm:** `oldest_age` returns to 0.

### Redelivery loop on one message

- **Symptom:** `sinew.consumer.lease.lost` rising, one message repeating.
- **Cause:** the handler outlasts the lock or lease.
- **Check:** handler duration (`sinew.consumer.duration`), the transport's lock or visibility option.
- **Fix:** lengthen the lock within the renewal limit, or shorten the handler.
- **Confirm:** lease losses stop.

### Quarantine spike

- **Symptom:** `sinew.quarantine.added` by `sinew.reason` rising.
- **Cause:** a contract version that readers do not know, or a poison message.
- **Check:** the reason tag and [Quarantine](/guide/durability/quarantine).
- **Fix:** deploy the readers, then replay.
- **Confirm:** `sinew.quarantine.resolved` with `replayed`.
- **Reason `UnreadableOutboxRow`:** the relay parked a damaged outbox row. Follow [the outbox runbook](/guide/operations/outbox-runbook#a-parked-row).

### Receiver not running

- **Symptom:** `sinew.receiver.running` is 0, `ReceiversHealthCheck` unhealthy or degraded.
- **Cause:** unhealthy means the delivery loop died and replacement is pending or failing. Degraded means the [circuit breaker](/guide/messaging/consumer-lifecycle#pause-during-an-outage) paused it because its handlers kept failing.
- **Check:** `sinew.receiver.restarts` and `sinew.receiver.pauses`, logs.
- **Fix:** correct the broker access or settings the log names, or restore what the handlers depend on.
- **Confirm:** the gauge returns to 1.

## Capacity and limits

Metric tags come from fixed names and the manifest, not from message content. No tail or head sampling setting exists in Sinew: sample in the OpenTelemetry SDK or Collector. No performance figure is recorded for telemetry cost.

## Related

- [Metrics reference](/reference/metrics)
- [Messaging telemetry](/guide/messaging/telemetry)
- [Diagnostics CLI](/guide/diagnostics)
- [Quarantine](/guide/durability/quarantine)
- [Hosting](/guide/hosting)
