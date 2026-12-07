# Metrics reference

Sinew publishes metrics through one `System.Diagnostics.Metrics.Meter` named `Sinew`. Subscribe with `AddMeter("Sinew")` on the OpenTelemetry `MeterProviderBuilder` (`AddSinewInstrumentation()` is planned and not built). Names, units and attributes follow OpenTelemetry semantic-convention style: dot-separated lowercase names, UCUM units, and the standard `messaging.*` and `error.type` attributes where they exist. Transport operations also emit the standard OpenTelemetry messaging metrics.

## Conventions

- **Prefix.** Framework metrics start with `sinew.`. Standard messaging metrics keep their `messaging.` names.
- **Units.** `s` for durations, `By` for sizes, `1` for ratios and states, and annotations in braces for counts (`{message}`, `{request}`, `{key}`).
- **Instrument types.** Histograms for durations and sizes, counters for events, up-down counters for in-flight counts, and observable gauges for state read from the store or broker.
- **Bounded attributes.** Every attribute value comes from the manifest, configuration or a fixed enum. Message content, user IDs and ordering-key values are never attributes. Tenant is attached only when `Telemetry:TenantTag` is `TopN`, limited to the top `Telemetry:TenantTagLimit` tenants plus `other`.
- **Prometheus.** With the OpenTelemetry Prometheus exporter, dots become underscores, counters get `_total`, and units become suffixes: `sinew.outbox.oldest_age` is `sinew_outbox_oldest_age_seconds`.

## Common attributes

| Attribute | Values | Used on |
|---|---|---|
| `sinew.route` | Route ID from the manifest (the `[Message]` name, or the CLR type's full name) | Most metrics |
| `sinew.message.kind` | `command`, `query`, `event`, `integration_event`, `stream_query` | Dispatch |
| `sinew.outcome` | `success`, `shed`, `denied`, `invalid`, `not_found`, `conflict`, `error`, `cancelled` | Dispatch, sagas, tools |
| `sinew.caller.kind` | `user`, `service`, `workload`, `system`, `agent`, `device` | Dispatch, access, tools |
| `sinew.priority` | `critical`, `high`, `normal`, `best_effort` | Admission |
| `sinew.reason` | Metric-specific enum (listed below) | Admission, access, quarantine |
| `sinew.store` | Store provider (`postgresql`, `sqlserver`, `cosmosdb`, ...) | Outbox, relay, CDC |
| `sinew.shard` | Outbox shard number | Outbox, relay |
| `sinew.tenant` | Tenant ID (top N) or `other` | Only with `TenantTag: TopN` |
| `messaging.system` | `servicebus`, `kafka`, `rabbitmq`, `aws_sqs`, `gcp_pubsub`, `eventhubs`, `mqtt`, `dapr`, `sinew_db_queue`, `sinew_local` | Transport metrics |
| `messaging.destination.name` | Physical topic, queue or exchange | Transport metrics |
| `messaging.consumer.group.name` | Consumer group or subscription | Consumer metrics |
| `messaging.destination.partition.id` | Partition ID | Consumer lag (partitioned transports) |
| `error.type` | Exception type name or a fixed error code | Failures |

## Dispatch

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.dispatch.duration` | Histogram | s | `sinew.route`, `sinew.message.kind`, `sinew.outcome`, `sinew.caller.kind` | Time from pipeline entry to result, including rejected dispatches |
| `sinew.dispatch.active` | UpDownCounter | {dispatch} | `sinew.route` | Dispatches in flight |

**Emitted today (stage 1).** Only `sinew.dispatch.duration`, tagged `sinew.route` and `sinew.outcome`; the activity named `dispatch <route>` carries the same two tags. A dispatch that finds no route is recorded with the message type as `sinew.route`, outcome `not_found` and a duration of 0, because no pipeline ran. A caller that cancels is tagged `cancelled` and is not an error. `sinew.message.kind`, `sinew.caller.kind` and `sinew.dispatch.active` are designed, not emitted yet.

Histogram buckets: 0.00001, 0.0001, 0.0005, 0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10 seconds.

## Admission and access

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.admission.rejected` | Counter | {request} | `route`, `priority`, `reason` (`overload`, `deadline`, `rate_limit`) | Dispatches rejected by admission or rate limits |
| `sinew.admission.limit` | Gauge | {request} | `route` | Current adaptive concurrency limit |
| `sinew.admission.shed_level` | Gauge | 1 | — | Current shed level, 0 to 3 |
| `sinew.access.denied` | Counter | {decision} | `route`, `caller.kind`, `reason` (`caller_kind`, `policy`, `resource`, `tenant`, `unauthenticated`) | Denied dispatches |
| `sinew.audit.records` | Counter | {record} | `sinew.audit.action` (`as_system`, `for_tenant`, `discard`, `replay`, `tool_call`, `deny`, `operator`) | Audit records written |
| `sinew.audit.dropped` | Counter | {record} | — | Audit records dropped because the sink fell behind |

## Idempotency and duplicates

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.idempotency.hits` | Counter | {request} | `route`, `sinew.result` (`replayed`, `conflict`, `waited`) | Requests answered from an idempotency receipt, or rejected as conflicting |
| `sinew.duplicates` | Counter | {message} | `route`, `sinew.layer` (`api`, `broker`, `consumer`, `saga`, `replay`) | Duplicates detected, per idempotency layer |

## Outbox, relay and CDC

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.outbox.staged` | Counter | {message} | `route` | Messages written to the outbox (committed) |
| `sinew.outbox.backlog` | Gauge | {message} | `store`, `shard` | Ready messages not yet sent |
| `sinew.outbox.oldest_age` | Gauge | s | `store`, `shard` | Age of the oldest Ready message. Primary relay health signal |
| `sinew.relay.latency` | Histogram | s | `messaging.system`, `messaging.destination.name` | Commit to broker acknowledgement |
| `sinew.relay.batch.size` | Histogram | {message} | `messaging.system` | Messages per send batch |
| `sinew.relay.lease.lost` | Counter | {lease} | `store`, `shard` | Relay leases lost or fenced |
| `sinew.cdc.lag` | Gauge | s | `store` | Commit time to the relay reading the change |
| `sinew.cdc.retained` | Gauge | By | `store` | Log retained for the relay (PostgreSQL WAL held by the slot) |
| `messaging.client.sent.messages` | Counter | {message} | `messaging.system`, `messaging.destination.name`, `error.type` | Standard: messages sent to the broker |
| `messaging.client.operation.duration` | Histogram | s | `messaging.system`, `messaging.operation.name`, `messaging.destination.name`, `error.type` | Standard: duration of send and settle calls |

## Consumers

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `messaging.process.duration` | Histogram | s | `messaging.system`, `messaging.destination.name`, `messaging.consumer.group.name`, `route`, `error.type` | Standard: handler processing time, including the dedupe commit |
| `messaging.client.consumed.messages` | Counter | {message} | `messaging.system`, `messaging.destination.name`, `messaging.consumer.group.name`, `error.type` | Standard: messages received |
| `sinew.consumer.lag` | Gauge | {message} | `messaging.system`, `messaging.destination.name`, `messaging.consumer.group.name`, `messaging.destination.partition.id` | Messages behind the head (where the broker exposes it) |
| `sinew.consumer.lag.age` | Gauge | s | `messaging.system`, `messaging.destination.name`, `messaging.consumer.group.name` | Age of the oldest unprocessed message (where the broker exposes enqueue time) |
| `sinew.consumer.retries` | Counter | {attempt} | `route`, `sinew.error_action` (`retry_inline`, `retry_with_cooldown`, `schedule`) | Retries by error action |
| `sinew.consumer.lease.lost` | Counter | {lease} | `route`, `messaging.system` | Message locks or partition assignments lost mid-handler |

The Azure Storage Queues adapter emits `sinew.consumer.lease.lost` itself, with `messaging.system` = `azure_storage_queues` and `messaging.destination.name` (the queue), when a message lease cannot be renewed. It does not set `route`.
| `sinew.listener.state` | Gauge | 1 | `sinew.listener` | 0 running, 1 paused, 2 circuit open, 3 stopped |
| `sinew.tenant.throttled` | Counter | {message} | `tenant`, `reason` (`quota`, `fairness`) | Messages delayed by tenant quotas or fair queueing |

## Ordering

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.ordering.active_keys` | Gauge | {key} | `route` | Keyed lanes currently held |
| `sinew.ordering.parked_keys` | Gauge | {key} | `route` | Keys blocked behind a failing message |
| `sinew.ordering.key_skew` | Gauge | 1 | `route` | Share of the last minute's messages that went to the busiest key. The key itself is logged, not tagged |

## Quarantine

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.batch.size` | Histogram | {message} | `sinew.consumer`, `sinew.trigger` (`size`, `time`) | [Batch processing](/guide/messaging/batch-processing). Messages in a batch handed to the handler |
| `sinew.batch.wait` | Histogram | s | `sinew.consumer` | Batch processing. First message of a batch arriving to hand-over |
| `sinew.batch.duration` | Histogram | s | `sinew.consumer`, `sinew.outcome` (`committed`, `failed`) | Batch processing. Handler and commit, per run of the handler; an isolated batch records the failed run and each single-message run |
| `sinew.batch.isolations` | Counter | {batch} | `sinew.consumer` | Batch processing. Batches rolled back and rerun one message at a time |
| `sinew.ordered.retries` | Counter | {message} | `sinew.consumer` | [Ordered processing](/guide/messaging/ordered-processing). Retries run in process while the message kept its key |
| `sinew.ordered.wait` | Histogram | s | `sinew.consumer` | Ordered processing. Time waiting behind earlier messages of the key; recorded only for messages that waited |
| `sinew.ordered.interrupted` | Counter | {message} | `sinew.consumer` | Ordered processing. Messages sent back unhandled because the message ahead failed to settle |
| `sinew.quarantine.added` | Counter | {message} | `route`, `reason` | Messages quarantined. Reasons: `HandlerError`, `RetriesExhausted`, `Invalid`, `UnknownContract`, `IdConflict`, `AccessDenied`, `Expired`, `KeyUnavailable`, `TenantUnknown` |
| `sinew.quarantine.size` | Gauge | {message} | `route`, `reason` | Messages currently in quarantine |
| `sinew.quarantine.replayed` | Counter | {message} | `route` | Messages replayed by operators |

## Sagas and scheduling

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.saga.started` | Counter | {saga} | `sinew.saga` | Saga instances started |
| `sinew.saga.completed` | Counter | {saga} | `saga`, `outcome` (`completed`, `compensated`) | Saga instances completed |
| `sinew.saga.timeouts` | Counter | {saga} | `saga` | Timeouts fired |
| `sinew.saga.conflicts` | Counter | {conflict} | `saga` | Optimistic-concurrency conflicts (retried) |
| `sinew.schedule.pending` | Gauge | {message} | `store` | Scheduled messages not yet due |
| `sinew.schedule.delay` | Histogram | s | `route` | Actual dispatch time minus due time |
| `sinew.recurring.runs` | Counter | {run} | `sinew.recurring`, `outcome` (`run`, `skipped`, `missed`) | Recurring message evaluations |

## Payloads and encryption

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.payload.size` | Histogram | By | `route` | Serialized payload size at staging |
| `sinew.claim_check.uploads` | Counter | {message} | `route` | Payloads moved to claim-check storage |
| `sinew.keyvault.calls` | Counter | {call} | `sinew.keyvault.operation` (`wrap`, `unwrap`), `sinew.keyvault.outcome` (`success`, `failure`) | Calls the Key Vault key provider makes to Key Vault. Built |
| `sinew.keyvault.cache.hits` | Counter | {hit} | none | Keys the Key Vault key provider served from its cache. Built |
| `sinew.encryption.kms.duration` | Histogram | s | `sinew.kms.provider`, `sinew.kms.operation` (`wrap`, `unwrap`), `error.type` | Key provider calls |

## AI

| Metric | Type | Unit | Attributes | Description |
|---|---|---|---|---|
| `sinew.mcp.tool.calls` | Counter | {call} | `sinew.tool`, `outcome`, `caller.kind` | MCP tool invocations |
| `sinew.ai.budget.consumed` | Counter | {token} | `sinew.budget` | Tokens counted against budgets |
| `sinew.ai.budget.exhausted` | Counter | {request} | `budget` | Requests rejected or stopped by a budget |
| `sinew.ai.model.throttled` | Counter | {request} | `gen_ai.provider.name`, `outcome` (`waited`, `shed`) | Provider 429 responses handled by `UseModelRateLimit` |

Model latency and token usage per call come from `Microsoft.Extensions.AI`'s own OpenTelemetry middleware (`gen_ai.client.operation.duration`, `gen_ai.client.token.usage`).

## Component metrics

These finer-grained instruments are emitted by individual components and are described on their design pages. They use the same conventions as the metrics above. Dashboards and alerts should start from the metrics above; use these when investigating a specific component.

| Metric | Type | Notes | Defined in |
|---|---|---|---|
| `sinew.access.agent_calls` | Counter | `route`, `tool`, `outcome` | [caller identity and access](/design/caller-identity-and-access) |
| `sinew.access.cache` | Counter | `result` (`hit`, `miss`) | [caller identity and access](/design/caller-identity-and-access) |
| `sinew.access.elevations` | Counter | `route`, `reason` | [caller identity and access](/design/caller-identity-and-access) |
| `sinew.access.evaluation.duration` | Histogram (s) | `policy` | [caller identity and access](/design/caller-identity-and-access) |
| `sinew.admission.in_flight` | Gauge | Per route and host | [admission control](/design/admission-control) |
| `sinew.admission.overload` | Gauge | `u` | [admission control](/design/admission-control) |
| `sinew.admission.queue.wait` | Histogram | Critical queue wait | [admission control](/design/admission-control) |
| `sinew.admission.rtt` | Gauge | `shortRtt`, `longRtt` per route | [admission control](/design/admission-control) |
| `sinew.audit.failures` | Counter | Alert on any | [security](/design/security) |
| `sinew.claim_check.download.duration` | Histogram (s) | `store` | [envelope and codecs](/design/envelope-and-codecs) |
| `sinew.clock.skew` | Gauge | Offset to the database clock | [scheduling](/design/scheduling) |
| `sinew.consumer.checkpoint.lock_wait` | Histogram | Checkpoint row contention | [consumer host](/design/consumer-host) |
| `sinew.consumer.clock_skew` | Counter | `consumer` | [message store schema](/design/message-store-schema) |
| `sinew.consumer.duration` | Histogram | Handler plus commit | [consumer host](/design/consumer-host) |
| `sinew.consumer.fenced` | Counter | Late commits rejected | [consumer host](/design/consumer-host) |
| `sinew.consumer.handled` | Counter | Tag `outcome`: success, duplicate, retry, quarantined | [consumer host](/design/consumer-host) |
| `sinew.consumer.hot_key` | Gauge | Top keys by queued messages (bounded) | [consumer host](/design/consumer-host) |
| `sinew.consumer.key_blocked` | Counter | Poison under `ParkKey`; alert | [consumer host](/design/consumer-host) |
| `sinew.contract.deprecated_published` | Counter | `contract`, `version` | [versioning and compatibility](/design/versioning-and-compatibility) |
| `sinew.contract.received` | Counter | `contract`, `version`, `upcast` (`true`, `false`) | [versioning and compatibility](/design/versioning-and-compatibility) |
| `sinew.envelope.received` | Counter | `envelope_version`, `transport` | [versioning and compatibility](/design/versioning-and-compatibility) |
| `sinew.envelope.rejected` | Counter | `reason`, `transport` | [envelope and codecs](/design/envelope-and-codecs) |
| `sinew.hook.after_commit.failures` | Counter | `route`, `hook` | [dispatcher and pipeline](/design/dispatcher-and-pipeline) |
| `sinew.idempotency.wait` | Histogram (s) | `route` | [dispatcher and pipeline](/design/dispatcher-and-pipeline) |
| `sinew.recurring.fired` | Counter | Tag `name` | [scheduling](/design/scheduling) |
| `sinew.recurring.skipped` | Counter | Tag `name`, `reason`: overlap, missed, paused | [scheduling](/design/scheduling) |
| `sinew.relay.circuit.state` | Gauge | 0 closed, 1 half-open, 2 open | [relay](/design/relay) |
| `sinew.relay.resent` | Counter | Rows sent more than once | [relay](/design/relay) |
| `sinew.relay.send.duration` | Histogram | Per batch | [relay](/design/relay) |
| `sinew.relay.sent` | Counter | Messages accepted by the broker | [relay](/design/relay) |
| `sinew.saga.active` | Gauge | Sampled count per saga type | [sagas](/design/sagas) |
| `sinew.saga.late_messages` | Counter | Handled on tombstones | [sagas](/design/sagas) |
| `sinew.saga.not_found` | Counter | Tag `result`: retried, quarantined, ignored | [sagas](/design/sagas) |
| `sinew.saga.timeout.stale` | Counter |  | [sagas](/design/sagas) |
| `sinew.schedule.cancelled` | Counter | Tag `stage`: scheduled, outbox, tombstone, unknown | [scheduling](/design/scheduling) |
| `sinew.schedule.lateness` | Histogram | Delivery time minus `due_at` | [scheduling](/design/scheduling) |
| `sinew.schedule.promoted` | Counter |  | [scheduling](/design/scheduling) |
| `sinew.store.cleanup.blocked` | Counter | `table` (cleanup skipped because rows are still `ready`) | [message store schema](/design/message-store-schema) |
| `sinew.store.cleanup.duration` | Histogram (s) | `table` | [message store schema](/design/message-store-schema) |
| `sinew.store.partitions_ahead` | Gauge | `table`, `database` | [message store schema](/design/message-store-schema) |
| `sinew.store.schema_version` | Gauge | `component` | [message store schema](/design/message-store-schema) |
| `sinew.tenancy.catalog.cache_hit_ratio` | Gauge |  | [multi tenancy](/design/multi-tenancy) |
| `sinew.tenancy.connections` | Gauge | Open connections per instance | [multi tenancy](/design/multi-tenancy) |
| `sinew.tenancy.move.duration` | Histogram | Per step | [multi tenancy](/design/multi-tenancy) |
| `sinew.tenancy.resolution.failures` | Counter | Tag `reason`: unknown, suspended, conflict, not-allowed | [multi tenancy](/design/multi-tenancy) |
| `sinew.tenancy.sources` | Gauge | Relay sources by state | [multi tenancy](/design/multi-tenancy) |
| `sinew.uow.commit.duration` | Histogram (s) | `store` | [dispatcher and pipeline](/design/dispatcher-and-pipeline) |

## Emitted by the messaging core

The `Sinew.Messaging` package (stage 3) emits these instruments on the `Sinew` meter, created from `IMeterFactory` when one is passed to the relay, consumer or saga host. Everything else in the tables above is designed and not emitted yet. Attribute names differ from the designed tables in two places, recorded in the stage 3 assumptions: the `sinew.consumer` and `sinew.saga` tags are used where the design says `route` and `saga`.

| Metric | Type | Unit | Attributes | Emitted by |
|---|---|---|---|---|
| `sinew.schedule.scheduled` | Counter | {message} | `sinew.staging` (`transaction`, `own-transaction`) | [Scheduling](/guide/messaging/scheduling). Counted when `ScheduleAsync` stages the message |
| `sinew.schedule.cancelled` | Counter | {message} | `sinew.result` (`cancelled`, `not-cancellable`) | [Scheduling](/guide/messaging/scheduling). Not the designed `stage` tag: `not-cancellable` covers unknown, already cancelled and already claimed |
| `sinew.recurring.runs` | Counter | {run} | `sinew.recurring`, `outcome` (`run`, `missed`, `skipped`) | [Scheduling](/guide/messaging/scheduling). `run` on time, `missed` a late catch-up that was staged, `skipped` a late occurrence not staged (`Missed.Skip`) |
| `sinew.idempotency.requests` | Counter | {request} | `outcome` (`executed`, `replayed`, `mismatch`, `in-progress`, `declined`) | [Idempotency receipts](/guide/durability/idempotency-receipts). Every keyed request, for handler receipts and idempotent HTTP routes. Not the designed `sinew.idempotency.hits`: it counts executions too and has no `route` tag |
| `sinew.outbox.publish` | Counter | {message} | `sinew.staging` (`transaction`, `own-transaction`) | [Publishing integration events](/guide/messaging/publishing-integration-events). Counted when `PublishAsync` stages the event, so a transaction that later rolls back still counted its events. The designed `sinew.outbox.staged` (committed rows, tag `route`) is not emitted |
| `sinew.direct.publish` | Counter | {message} | `messaging.destination.name`, `sinew.outcome` (`sent`, `failed`) | [Direct publish](/guide/messaging/direct-publish). A cancelled call is not counted, because whether the broker saw the message is unknown |
| `sinew.relay.leases.held` | Observable gauge | {lease} | none | Outbox relay, read from the relay status. 0 on a standby instance and before the first cycle |
| `sinew.relay.shards.backing_off` | Observable gauge | {shard} | none | Outbox relay. Shards skipped until a backoff passes after a failed send |
| `sinew.relay.shards.failing` | Observable gauge | {shard} | none | Outbox relay. Shards whose last attempt found a row the relay could not prepare for sending. Above 0 means a blocked shard that needs an operator; see the [outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.relay.cycle.age` | Observable gauge | s | none | Outbox relay. Seconds since the last completed cycle; no value before the first. Above the lease lifetime means a stalled relay |
| `sinew.entra.app_only.denied` | Counter | {request} | `sinew.mode` (`enforced`, `report_only`), `sinew.reason` (`not_allowed`, `no_client_id`) | [Entra app-only callers](/guide/security/entra-app-only), in `Sinew.AspNetCore`. The application ID is in the log, not a tag |
| `sinew.relay.sent` | Counter | {message} | `sinew.shard` | [Outbox relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.lease.lost` | Counter | {lease} | `sinew.shard` | Outbox relay |
| `sinew.relay.shard.failures` | Counter | {failure} | `sinew.shard` | Outbox relay. An attempt on a shard found a claimed row it could not prepare for sending (an unreadable envelope, say). That shard backs off; the others continue |
| `sinew.relay.resent` | Counter | {message} | `sinew.shard` | Outbox relay. Rows sent after an earlier attempt failed. A send whose acknowledgement a crash lost is not counted, because the store does not record it |
| `sinew.relay.batch.size` | Histogram | {message} | `messaging.destination.name` | Outbox relay. Messages per batch |
| `sinew.relay.send.duration` | Histogram | s | `messaging.destination.name` | Outbox relay. Time the broker took to accept a batch |
| `sinew.relay.latency` | Histogram | s | `messaging.destination.name` | Outbox relay. Staging to broker acceptance, measured from the envelope time set at staging, not at commit |
| `sinew.consumer.duration` | Histogram | s | `sinew.consumer`, `sinew.outcome` | Consumer. Envelope checks, handler and commit, for every settled delivery |
| `sinew.duplicates` | Counter | {message} | `sinew.layer` (`consumer`, `saga`), `sinew.consumer` | [Consumer](/guide/messaging/consumer-and-inbox), saga runtime |
| `sinew.consumer.handled` | Counter | {message} | `sinew.consumer`, `sinew.outcome` (`success`, `duplicate`, `retry`, `rejected`) | Consumer |
| `sinew.consumer.hook.failures` | Counter | {failure} | `sinew.hook` (`on-succeeded`, `on-failed`) | [Consumer lifecycle](/guide/messaging/consumer-lifecycle). A hook threw. After `on-succeeded` the message is not completed; after `on-failed` the consumer's decision stands |
| `sinew.quarantine.added` | Counter | {message} | `sinew.reason` (the reject reason code) | Consumer lifecycle. A rejected message was written to the quarantine; a redelivery of one already active is not counted. Not the designed `route` tag. `sinew.quarantine.size` and `sinew.quarantine.replayed` are not emitted |
| `sinew.quarantine.resolved` | Counter | {message} | `sinew.resolution` (`replayed`, `discarded`) | Consumer lifecycle, `QuarantineService`. Counted when a record is resolved. Replaces the designed `sinew.quarantine.replayed` for now |
| `sinew.saga.started`, `sinew.saga.completed`, `sinew.saga.timeouts`, `sinew.saga.timeout.stale`, `sinew.saga.conflicts`, `sinew.saga.late_messages` | Counter | {saga}, {timeout}, {conflict}, {message} | `sinew.saga` | [Sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.not_found` | Counter | {message} | `sinew.saga`, `result` (`retried`, `ignored`, `quarantined`) | Sagas |
| `sinew.retention.deleted` | Counter | {row} | `sinew.kind` (`outbox`, `inbox`, `quarantine`, `receipt`) | [Retention](/guide/messaging/retention). Counted per batch |
| `sinew.retention.failures` | Counter | {failure} | `sinew.kind` | Retention. A kind threw; the next interval tries again |
| `sinew.receiver.restarts` | Counter | {restart} | `sinew.consumer` | [Consumer host](/guide/messaging/consumer-host#receiver-restart). A receiver whose delivery loop died was replaced |
| `sinew.receiver.running` | Observable gauge | {receiver} | `sinew.consumer` | Consumer host. 1 while delivering; 0 while starting, being replaced or stopped |
| `sinew.consumer.in_flight` | Up-down counter | {message} | `sinew.consumer` | Consumer. Deliveries being handled now, from the envelope check to the decision |
| `sinew.consumer.backlog` | Observable gauge | {message} | `sinew.consumer` | Consumer host. Messages waiting in the source, sampled every `BacklogSampleInterval`. Only for transports that implement `IBacklogReportingReceiver` (Storage Queues: the approximate count, which includes leased messages and lags) |
| `sinew.outbox.backlog` | Observable gauge | {message} | none | Outbox. Rows due and not sent, sampled by an instance that runs the relay. Every sampling instance reports the same value: take the max, not the sum. No value for a store without `IOutboxBacklogStore` |
| `sinew.outbox.oldest_age` | Observable gauge | s | none | Outbox. How long the oldest due unsent row has waited past its due time; 0 when none |

## Related

- [Observability](/guide/observability)
- [Configuration reference](/reference/configuration)
- [Admission and load shedding](/guide/hyperscale/admission)
