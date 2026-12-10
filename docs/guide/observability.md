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

| Name | Type | Unit | Tags | Meaning |
|---|---|---|---|---|
| `sinew.dispatch.duration` | Histogram | `s` | `sinew.route`, `sinew.outcome` | Dispatch time |
| `sinew.outbox.publish` | Counter | `{message}` | `sinew.staging` | Events staged |
| `sinew.outbox.backlog` | Gauge | `{message}` | none | Due, unsent outbox rows at the last sample. Take the max across instances |
| `sinew.outbox.oldest_age` | Gauge | `s` | none | Age past due of the oldest unsent row; 0 when none |
| `sinew.relay.sent` | Counter | `{message}` | `sinew.shard` | Accepted by the broker |
| `sinew.relay.resent` | Counter | `{message}` | `sinew.shard` | Sent after an earlier failed attempt |
| `sinew.relay.batch.size` | Histogram | `{message}` | | Batch size |
| `sinew.relay.send.duration` | Histogram | `s` | | Broker accept time |
| `sinew.relay.latency` | Histogram | `s` | | Staging to broker accept |
| `sinew.relay.lease.lost` | Counter | `{lease}` | `sinew.shard` | Lease lost or fenced |
| `sinew.relay.shard.failures` | Counter | `{failure}` | `sinew.shard` | A claimed row could not be prepared |
| `sinew.relay.leases.held` | Gauge | `{lease}` | | Shard leases held by this relay |
| `sinew.relay.shards.backing_off` | Gauge | `{shard}` | | Shards skipped after a failed send |
| `sinew.relay.shards.failing` | Gauge | `{shard}` | | Shards blocked on an unpreparable row; above 0 needs an operator |
| `sinew.relay.cycle.age` | Gauge | `s` | | Seconds since the last completed cycle |
| `sinew.consumer.handled` | Counter | | `sinew.consumer`, `sinew.outcome` | Messages settled |
| `sinew.consumer.duration` | Histogram | `s` | | Delivery time |
| `sinew.consumer.in_flight` | UpDownCounter | `{message}` | `sinew.consumer` | Deliveries being handled |
| `sinew.consumer.backlog` | Gauge | `{message}` | `sinew.consumer` | Messages waiting; only for transports with `IBacklogReportingReceiver` (Storage Queues, RabbitMQ) |
| `sinew.consumer.lease.lost` | Counter | `{lease}` | `messaging.system`, `messaging.destination.name` | Lock lost mid-handler (Service Bus, Storage Queues, RabbitMQ, Functions) |
| `sinew.consumer.hook.failures` | Counter | `{failure}` | `sinew.hook` | A lifecycle hook threw |
| `sinew.duplicates` | Counter | `{message}` | `sinew.layer`, `sinew.consumer` | Duplicates caught |
| `sinew.quarantine.added` | Counter | `{message}` | `sinew.reason` | Messages quarantined |
| `sinew.quarantine.resolved` | Counter | `{message}` | `sinew.resolution` | Replayed or discarded |
| `sinew.receiver.running` | Gauge | `{receiver}` | `sinew.consumer` | 1 while delivering |
| `sinew.receiver.restarts` | Counter | `{restart}` | `sinew.consumer` | Receiver replaced after a fault |
| `sinew.ordered.retries`, `sinew.ordered.interrupted`, `sinew.ordered.wait` | Counter, Counter, Histogram | `{message}`, `{message}`, `s` | | Ordered subscriptions |
| `sinew.batch.size`, `sinew.batch.wait`, `sinew.batch.duration`, `sinew.batch.isolations` | Histogram and Counter | | | Batch handlers |
| `sinew.saga.started`, `completed`, `timeouts`, `timeout.stale`, `conflicts`, `late_messages`, `not_found` | Counter | | | Saga activity |
| `sinew.schedule.scheduled`, `sinew.schedule.cancelled`, `sinew.recurring.runs`, `sinew.idempotency.requests` | Counter | | | Scheduling and idempotency |
| `sinew.direct.publish` | Counter | `{message}` | `messaging.destination.name`, `sinew.outcome` | Direct publishes |
| `sinew.retention.deleted`, `sinew.retention.failures` | Counter | | `sinew.kind` | Retention loop |
| `sinew.keyvault.calls`, `sinew.keyvault.cache.hits` | Counter | | | Key Vault provider |
| `sinew.entra.app_only.denied` | Counter | `{request}` | `sinew.mode`, `sinew.reason` | App-only tokens denied, or that would be in report-only mode ([Entra app-only callers](/guide/security/entra-app-only)) |

Units not shown above are in the instrument description. A reference page with generated checks is the metrics reference's job: [Metrics reference](/reference/metrics).

### Health checks

Register each with `AddCheck<T>`; no single call registers them all.

| Class | Unhealthy when | Degraded when |
|---|---|---|
| `OutboxRelayHealthCheck` | No cycle has completed yet, the last cycles failed, a shard is blocked by a row it cannot prepare, or none completed within the lease lifetime | A shard backs off after a failed send |
| `MessageStoreHealthCheck` | A transaction cannot be opened | Never |
| `ReceiversHealthCheck` | A receiver waits to be replaced after its delivery loop died | Never |

Keep liveness separate from readiness: a broker outage should take an instance out of rotation, not restart it. Details: [Consumer host](/guide/messaging/consumer-host#health-checks) and [Failure behaviour](/guide/operations/failure-behaviour).

### Logs

Categories and event IDs are defined with the messaging code; see [Messaging telemetry](/guide/messaging/telemetry) for the log scope of a handler. Secrets and payloads are not logged; `NoSecretsInTelemetryTests` and the connection-secret tests cover this.

## Suggested alerts

Starting points; tune them from your own baseline. Prometheus names follow the OpenTelemetry conversion (dots to underscores, unit suffix).

| Alert | Condition | Why it matters | Severity |
|---|---|---|---|
| Outbox falling behind | `sinew_outbox_oldest_age_seconds > 60` for 5 minutes | Committed messages are not leaving | Page |
| Blocked shard | `sinew_relay_shards_failing > 0` for 5 minutes | A row the relay cannot prepare blocks its shard | Page |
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

### Receiver not running

- **Symptom:** `sinew.receiver.running` is 0, `ReceiversHealthCheck` unhealthy.
- **Cause:** the delivery loop died and replacement is pending or failing.
- **Check:** `sinew.receiver.restarts`, logs.
- **Fix:** correct the broker access or settings the log names.
- **Confirm:** the gauge returns to 1.

## Capacity and limits

Metric tags come from fixed names and the manifest, not from message content. No tail or head sampling setting exists in Sinew: sample in the OpenTelemetry SDK or Collector. No performance figure is recorded for telemetry cost.

## Related

- [Metrics reference](/reference/metrics)
- [Messaging telemetry](/guide/messaging/telemetry)
- [Diagnostics CLI](/guide/diagnostics)
- [Quarantine](/guide/durability/quarantine)
- [Hosting](/guide/hosting)
