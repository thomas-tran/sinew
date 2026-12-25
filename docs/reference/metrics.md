---
title: Metrics reference
description: Every metric, activity and health check Sinew emits today, with unit, instrument type, tags and where it comes from.
type: reference
area: operations
verified: 5457b84
---

# Metrics reference

::: info Status
Built. Tested on .NET 10 and .NET 11. Checked against the instrument registrations in `src/` at 5457b84 by `docs/scripts/check-reference.mjs`, which fails when a metric named here is not registered in code or a registered `sinew.*` metric is missing here. Verified against: in-process listeners in tests. Not verified: any metrics backend or exporter, and cardinality in a production system. Metrics that were designed but are not emitted are not listed here.
:::

## Instrumentation

| Item | Value |
|---|---|
| Meter name | `Sinew` (one meter; every package emits on it) |
| Subscribe | `AddMeter("Sinew")` on the OpenTelemetry `MeterProviderBuilder`, or any `MeterListener` |
| Meter creation | From `IMeterFactory` when the host provides one, otherwise a process-wide `Meter` |
| Activity source name | `Sinew` (one source; subscribe with `AddSource("Sinew")`) |
| Cost without a listener | Instruments are not recorded; activities are not started |
| Prometheus names | Dots become underscores, counters gain `_total`, units become suffixes |

## Dispatch

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.dispatch.duration` | Histogram (double) | `s` | `sinew.route`, `sinew.outcome` (`success`, `error`, `cancelled`, `shed`, `denied`, `invalid`, `not_found`, `conflict`) | Duration of a dispatch. A dispatch that finds no route records a duration of 0, the message type as `sinew.route` and outcome `not_found` | [Observability](/guide/observability) |

## Outbox and relay

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.outbox.publish` | Counter | `{message}` | `sinew.staging` (`transaction`, `own-transaction`) | Integration events staged by `PublishAsync`. Counted at staging, so a transaction that rolls back still counted its events | [Publishing integration events](/guide/messaging/publishing-integration-events) |
| `sinew.direct.publish` | Counter | `{message}` | `messaging.destination.name`, `sinew.outcome` (`sent`, `failed`) | Messages sent by direct publish. A cancelled call is not counted | [Direct publish](/guide/messaging/direct-publish) |
| `sinew.outbox.backlog` | Observable gauge | `{message}` | none | Outbox rows due and not yet sent, as of the last sample. Every sampling instance reports the same value: take the max, not the sum. No value for a store without backlog support | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.outbox.oldest_age` | Observable gauge | `s` | none | Seconds the oldest due, unsent row has waited past its due time; 0 when none waits | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.relay.sent` | Counter | `{message}` | `sinew.shard` | Messages the broker accepted from the relay | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.resent` | Counter | `{message}` | `sinew.shard` | Rows sent after at least one earlier attempt failed. A send whose acknowledgement was lost to a crash is not counted | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.lease.lost` | Counter | `{lease}` | `sinew.shard` | Relay leases lost or fenced | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.shard.failures` | Counter | `{failure}` | `sinew.shard` | Attempts on a shard that found a claimed row the relay could not prepare for sending | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.relay.rows.quarantined` | Counter | `{row}` | `sinew.shard` | Damaged outbox rows the relay moved to the quarantine. Always 0 unless `RelayOptions.UnreadableRows` is `Quarantine`. Each one is a message that was not sent | [Outbox runbook](/guide/operations/outbox-runbook#a-parked-row) |
| `sinew.relay.batch.size` | Histogram (long) | `{message}` | `messaging.destination.name` | Messages in a batch sent to the broker | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.send.duration` | Histogram (double) | `s` | `messaging.destination.name` | Time the broker took to accept a batch | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.latency` | Histogram (double) | `s` | `messaging.destination.name` | Time from staging to broker acceptance, measured from the envelope time set at staging | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `sinew.relay.leases.held` | Observable gauge | `{lease}` | none | Shard leases this relay holds. 0 on a standby instance and before the first cycle | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.relay.shards.backing_off` | Observable gauge | `{shard}` | none | Shards the relay skips until a backoff passes after a failed send | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.relay.shards.failing` | Observable gauge | `{shard}` | none | Shards whose last attempt found a row the relay could not prepare. Above 0 needs an operator | [Outbox runbook](/guide/operations/outbox-runbook) |
| `sinew.clock.skew` | Observable gauge | `s` | none | Host time minus database time, as last measured. Only for stores that implement `IStoreClock` | [Failure behaviour](/guide/operations/failure-behaviour#how-skew-is-detected) |
| `sinew.relay.cycle.age` | Observable gauge | `s` | none | Seconds since the relay last completed a cycle. No value before the first cycle | [Outbox runbook](/guide/operations/outbox-runbook) |

## Consumer

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.consumer.handled` | Counter | `{message}` | `sinew.consumer`, `sinew.outcome` (`success`, `duplicate`, `retry`, `rejected`) | Messages settled by a consumer | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| `sinew.consumer.duration` | Histogram (double) | `s` | `sinew.consumer`, `sinew.outcome` | Envelope checks, handler and commit, for every settled delivery | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| `sinew.consumer.in_flight` | Up-down counter | `{message}` | `sinew.consumer` | Deliveries being handled now | [Consumer host](/guide/messaging/consumer-host) |
| `sinew.consumer.backlog` | Observable gauge | `{message}` | `sinew.consumer` | Messages waiting in the consumer's source, as of the last sample. Only for transports that report a backlog | [Consumer host](/guide/messaging/consumer-host) |
| `sinew.consumer.hook.failures` | Counter | `{failure}` | `sinew.hook` (`on-succeeded`, `on-failed`) | Lifecycle hooks that threw | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `sinew.consumer.lease.lost` | Counter | `{lease}` | `messaging.system` (`servicebus`, `azure_storage_queues`, `eventhubs`, `rabbitmq`), `messaging.destination.name` | Message locks, or partitions, lost while the handler ran. Emitted by the Service Bus, Storage Queues, Event Hubs and RabbitMQ transports and by the Azure Functions adapter (which reports `messaging.system` as `servicebus`) | [Failure behaviour](/guide/operations/failure-behaviour) |
| `sinew.consumer.unreadable` | Counter | `{message}` | `messaging.system` (`eventhubs`), `messaging.destination.name` | Events that are not a message at all and were skipped before they reached a consumer | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `sinew.duplicates` | Counter | `{message}` | `sinew.layer` (`consumer`, `saga`), `sinew.consumer` | Duplicates detected by the inbox or the saga runtime | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| `sinew.idempotency.requests` | Counter | `{request}` | `outcome` (`executed`, `replayed`, `mismatch`, `in-progress`, `declined`) | Keyed requests handled by the idempotent executor | [Idempotency receipts](/guide/durability/idempotency-receipts) |
| `sinew.receiver.restarts` | Counter | `{restart}` | `sinew.consumer` | Receivers replaced after their delivery loop died | [Consumer host](/guide/messaging/consumer-host) |
| `sinew.receiver.pauses` | Counter | `{pause}` | `sinew.consumer` | Times a circuit breaker stopped the receiver | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `sinew.receiver.running` | Observable gauge | `{receiver}` | `sinew.consumer` | 1 while the receiver delivers, 0 while starting, being replaced, paused or stopped | [Consumer host](/guide/messaging/consumer-host) |

## Ordering and batching

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.ordered.retries` | Counter | `{message}` | `sinew.consumer` | Retries run in this process while the message kept its ordering key | [Ordered processing](/guide/messaging/ordered-processing) |
| `sinew.ordered.interrupted` | Counter | `{message}` | `sinew.consumer` | Messages sent back unhandled because the message ahead of them failed to settle | [Ordered processing](/guide/messaging/ordered-processing) |
| `sinew.ordered.wait` | Histogram (double) | `s` | `sinew.consumer` | Time a message waited for earlier messages of its key. Recorded only for messages that waited | [Ordered processing](/guide/messaging/ordered-processing) |
| `sinew.batch.size` | Histogram (long) | `{message}` | `sinew.consumer`, `sinew.trigger` (`size`, `time`) | Messages in a batch handed to a batch handler | [Batch processing](/guide/messaging/batch-processing) |
| `sinew.batch.wait` | Histogram (double) | `s` | `sinew.consumer` | First message of a batch arriving to hand-over | [Batch processing](/guide/messaging/batch-processing) |
| `sinew.batch.duration` | Histogram (double) | `s` | `sinew.consumer`, `sinew.outcome` (`committed`, `failed`) | Batch handler and commit, per run of the handler | [Batch processing](/guide/messaging/batch-processing) |
| `sinew.batch.isolations` | Counter | `{batch}` | `sinew.consumer` | Batches rolled back and rerun one message at a time | [Batch processing](/guide/messaging/batch-processing) |

## Claim check

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.claimcheck.payloads` | Counter | `{payload}` | `sinew.operation` (`store`, `restore`), `sinew.outcome` (`success`, `failed`, `refused`) | Payloads stored outside the broker or fetched back. `failed`: the store could not answer. `refused`: the reference or the bytes were wrong | [Claim check](/guide/durability/claim-check) |

## Cosmos DB store

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.cosmosdb.sequence.conflicts` | Counter | `{conflict}` | none | Commits of outbox messages that were repeated because another process committed first. A steady rate means too many processes commit at once | [Cosmos DB store](/guide/stores/cosmos-db) |

## Quarantine and retention

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.quarantine.added` | Counter | `{message}` | `sinew.reason` (a reject reason code, for example `UnknownContract`, `RetriesExhausted`, `UnreadableOutboxRow`) | Rejected messages and parked outbox rows written to the quarantine. A redelivery of one already quarantined is not counted | [Quarantine](/guide/durability/quarantine) |
| `sinew.quarantine.resolved` | Counter | `{message}` | `sinew.resolution` (`replayed`, `released`, `discarded`) | Quarantined messages an operator resolved. `released` is an outbox row put back in the outbox | [Quarantine](/guide/durability/quarantine) |
| `sinew.retention.deleted` | Counter | `{row}` | `sinew.kind` (`outbox`, `inbox`, `quarantine`, `receipt`) | Rows the retention loop deleted | [Retention](/guide/messaging/retention) |
| `sinew.retention.failures` | Counter | `{failure}` | `sinew.kind` | Retention runs of one kind that threw | [Retention](/guide/messaging/retention) |

## Sagas, scheduling and recurring messages

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.saga.started` | Counter | `{saga}` | `sinew.saga` | Saga instances started | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.completed` | Counter | `{saga}` | `sinew.saga` | Saga instances completed | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.timeouts` | Counter | `{saga}` | `sinew.saga` | Valid saga timeouts fired | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.timeout.stale` | Counter | `{timeout}` | `sinew.saga` | Timeout messages discarded as stale | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.conflicts` | Counter | `{conflict}` | `sinew.saga` | Optimistic-concurrency conflicts, retried | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.late_messages` | Counter | `{message}` | `sinew.saga` | Messages handled on a completed saga's tombstone | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.saga.not_found` | Counter | `{message}` | `sinew.saga`, `result` (`retried`, `ignored`, `quarantined`) | Messages that found no saga instance | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `sinew.schedule.scheduled` | Counter | `{message}` | `sinew.staging` (`transaction`, `own-transaction`) | Messages scheduled. Counted at staging | [Scheduling](/guide/messaging/scheduling) |
| `sinew.schedule.cancelled` | Counter | `{message}` | `sinew.result` (`cancelled`, `not-cancellable`) | Cancel calls by result | [Scheduling](/guide/messaging/scheduling) |
| `sinew.recurring.runs` | Counter | `{run}` | `sinew.recurring`, `outcome` (`run`, `missed`, `skipped`, `failed`) | Recurring occurrences handled | [Scheduling](/guide/messaging/scheduling) |

## Security

| Metric | Instrument | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|---|
| `sinew.access.denied` | Counter | `{denial}` | `sinew.route`, `sinew.reason` (`no-caller-context`, `caller-kind-not-allowed`, `no-policy-evaluator`, `policy-denied`, `resource-denied`, `no-subject`, `cross-site-request`) | Calls refused by the access guard, a resource authorizer or the HTTP adapter. Each is also logged as event 4 | [Access](/guide/security/access) |
| `sinew.keyvault.calls` | Counter | `{call}` | `sinew.keyvault.operation` (`wrap`, `unwrap`), `sinew.keyvault.outcome` (`success`, `failure`) | Calls the Key Vault key provider makes to Key Vault | [Key Vault](/guide/security/key-vault) |
| `sinew.keyvault.cache.hits` | Counter | `{hit}` | none | Keys served from the unwrapped-key cache | [Key Vault](/guide/security/key-vault) |
| `sinew.entra.app_only.denied` | Counter | `{request}` | `sinew.mode` (`enforced`, `report_only`), `sinew.reason` (`not_allowed`) | App-only tokens denied, or that would be denied in report-only mode | [Entra app-only callers](/guide/security/entra-app-only) |

## Activities

All activities use the activity source `Sinew`.

| Activity name | Kind | Started by | Tags set by the dispatcher or consumer |
|---|---|---|---|
| `dispatch <route id>` | Internal | Dispatcher | `sinew.route`, `sinew.outcome` |
| `create <destination>` | Producer | Outbox staging | Messaging tags |
| `publish <destination>` | Producer | Integration event publish | Messaging tags |
| `send <destination>` | Producer | Relay send | Messaging tags, links to the staging trace |
| `settle <destination>` | Client | Transport settlement | Messaging tags |
| `process <contract name>` | Consumer | Consumer | `sinew.outcome` |
| `saga <saga name>` | Internal | Saga host | Messaging tags |

The messaging tags and their exact values are described in [Messaging telemetry](/guide/messaging/telemetry).

## Health checks

| Check class | Registered with | Unhealthy when | Degraded when | Explained in |
|---|---|---|---|---|
| `OutboxRelayHealthCheck` | `AddCheck<OutboxRelayHealthCheck>` | The relay has not completed a cycle, cycles keep failing, a shard is blocked by an unreadable row, or no cycle completed within the lease lifetime | Shards are backing off after a failed send, or the host clock is too far from the database clock | [Outbox runbook](/guide/operations/outbox-runbook) |
| `MessageStoreHealthCheck` | `AddCheck<MessageStoreHealthCheck>` | The store does not accept a transaction | Never | [Failure behaviour](/guide/operations/failure-behaviour) |
| `ReceiversHealthCheck` | `AddCheck<ReceiversHealthCheck>` | A receiver is waiting to be replaced after its delivery loop died | A circuit breaker paused a receiver | [Consumer host](/guide/messaging/consumer-host) |
