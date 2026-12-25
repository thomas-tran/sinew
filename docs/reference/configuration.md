---
title: Configuration reference
description: Every option class Sinew reads today, with property name, type, default and valid range.
type: reference
area: operations
verified: 5457b84
---

# Configuration reference

::: info Status
Built. Tested on .NET 10 and .NET 11. Checked against the options classes in `src/` at 5457b84 by `docs/scripts/check-reference.mjs`, which fails when a property named here no longer exists. Sinew has no `Sinew` configuration section: every option below is set in code through the callback of the registration method named in the heading. Settings that were designed (scale tiers, admission, tenancy, cells, AI) have no code and are not listed. Not verified: valid ranges that the code does not enforce.
:::

Durations are `TimeSpan`. "Enforced" in the range column means the code throws for a value outside it.

## SinewOptions (AddSinew)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `MaxNestingDepth` | `int` | `16` | 1 or more (enforced) | Deepest a handler may dispatch from within a handler | [Handlers](/guide/handlers/) |
| `DefaultPublishStrategy` | `PublishStrategy` | `Sequential` | enum | How event handlers without `[PublishStrategy]` run | [Local events](/guide/handlers/events) |

## MessageSerializerOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `ServiceName` | `string` | entry assembly name, else `service` | any | Used in the envelope `source`, `/services/{ServiceName}` | [Envelope and contracts](/guide/messaging/envelope-and-contracts) |
| `MaxPayloadBytes` | `int` | `1048576` | at least 1 | Larger payloads are rejected as `Oversize` before decoding | [Envelope and contracts](/guide/messaging/envelope-and-contracts) |
| `KeyProvider` | `IMessageKeyProvider?` | `null` | any | Supplies keys for encrypted contracts; required when any contract is encrypted | [Encryption](/guide/security/encryption) |

## ClaimCheckOptions (UseClaimCheck, UseAzureBlobClaimCheck)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Threshold` | `int?` | `null`: the transport limit less 16 KiB | 0 or more (enforced); lowered to the default when above it | The largest payload that stays in the message | [Claim check](/guide/durability/claim-check) |

## CosmosDbStoreOptions (UseCosmosDb)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Partition` | `string` | `sinew` | Not empty (enforced) | The partition key value of every document of the store | [Cosmos DB store](/guide/stores/cosmos-db) |
| `PartitionKeyPath` | `string` | `/pk` | One top-level property the store does not use (enforced) | The partition key path of the container | [Cosmos DB store](/guide/stores/cosmos-db) |
| `LockDuration` | `TimeSpan` | `00:01:00` | Above 0, at most 1 day (enforced) | How long a crashed instance can keep others from the same message | [Cosmos DB store](/guide/stores/cosmos-db) |

## AzureContainerAppsOptions (UseAzureContainerApps)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `TerminationGracePeriod` | `TimeSpan` | `00:00:30` | 10 seconds or more (enforced) | The shutdown timeouts of the host and the messaging host follow from it | [Azure Container Apps](/guide/cloud/azure-container-apps) |

## TraceContextOptions (ConfigureTraceContext)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `TraceParentProperty` | `string` | `traceparent` | non-blank (enforced) | Wire property holding the trace parent | [Messaging telemetry](/guide/messaging/telemetry) |
| `TraceStateProperty` | `string?` | `tracestate` | non-blank and different from the trace parent name; `null` neither sends nor reads it (enforced) | Wire property holding the trace state | [Messaging telemetry](/guide/messaging/telemetry) |
| `PropagateBaggage` | `bool` | `false` | any | Carries W3C baggage (at most 8 KiB) to consumers | [Messaging telemetry](/guide/messaging/telemetry) |

## RelayOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Instance` | `string` | `relay-` plus a GUID | any | Name of this relay process | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `Shards` | `int` | `1` | at least 1; must equal the stager `Shards` | Outbox shards, one lease each | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `WireProfiles` | `WireProfiles?` | CloudEvents everywhere | must match the stager | Wire profile per route | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `BatchSize` | `int` | `100` | at least 1 | Most rows sent per shard and cycle | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `UnreadableRows` | `UnreadableRowPolicy` | `Block` | `Block`, `Quarantine`; `Quarantine` needs a store with `IOutboxQuarantineStore` | What happens to a damaged row. `Quarantine` parks it and gives up per-key order for its ordering key | [Quarantine](/guide/durability/quarantine#outbox-rows) |
| `LeaseTtl` | `TimeSpan` | `00:00:30` | above zero | Shard lease and row claims, renewed each cycle | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `BackoffInitial` | `TimeSpan` | `00:00:00.500` | above zero | Delay after the first failed send of a shard | [Outbox runbook](/guide/operations/outbox-runbook) |
| `BackoffMax` | `TimeSpan` | `00:00:30` | not below `BackoffInitial` | Longest delay between attempts of a failing shard | [Outbox runbook](/guide/operations/outbox-runbook) |
| `Jitter` | `Func<double>?` | random | 0 to 1 | Spreads backoff delays; tests set a constant | [Outbox runbook](/guide/operations/outbox-runbook) |
| `ActivePollInterval` | `TimeSpan` | `00:00:00.050` | above zero | Wait after a cycle that found work | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `IdlePollInterval` | `TimeSpan` | `00:00:01` | above zero | Wait after a cycle that found nothing | [Outbox and relay](/guide/messaging/outbox-and-relay) |

## MessageStagerOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Shards` | `int` | `1` | at least 1; must equal the relay `Shards` | Number of outbox shards | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| `WireProfiles` | `WireProfiles?` | CloudEvents everywhere | must match the relay | Refuses at staging a message a route profile cannot write | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |

## EfCoreStoreOptions (UseEntityFrameworkCore)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `ShareContextWithHandlers` | `bool` | `false` | needs a context without a retrying execution strategy | A `DbContext` injected into a handler is the context of the message's transaction | [Entity Framework Core store](/guide/stores/entity-framework-core#inject-the-context-into-the-handler) |

## MessagingHostOptions (UseHost)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `RunRelay` | `bool` | `true` | any | Runs the relay in this host | [Consumer host](/guide/messaging/consumer-host) |
| `RunReceivers` | `bool` | `true` | any | Runs a receiver per subscription | [Consumer host](/guide/messaging/consumer-host) |
| `RunMaintenance` | `bool` | `true` | any | Runs the maintenance loop (saga purge, retention) | [Retention](/guide/messaging/retention) |
| `RunRecurring` | `bool` | `false` | any | Runs the recurring schedules | [Scheduling](/guide/messaging/scheduling#recurring-messages) |
| `ShutdownTimeout` | `TimeSpan` | `00:00:25` | zero or more; keep it below `HostOptions.ShutdownTimeout` (30 s); zero cancels at once | Wait for in-flight work on stop | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `BacklogSampleInterval` | `TimeSpan` | `00:00:15` | zero turns sampling off | How often backlog gauges query the store and broker | [Metrics reference](/reference/metrics) |
| `ClockProbeInterval` | `TimeSpan` | `00:05:00` | zero turns the comparison off | How often the host clock is compared with the database clock | [Failure behaviour](/guide/operations/failure-behaviour#how-skew-is-detected) |
| `MaxClockSkew` | `TimeSpan?` | `null` (a twelfth of `LeaseTtl`, 2.5 s) | above zero | Difference above which the host warns | [Failure behaviour](/guide/operations/failure-behaviour#how-skew-is-detected) |
| `MaintenanceInterval` | `TimeSpan` | `00:01:00` | above zero | Time between maintenance runs | [Retention](/guide/messaging/retention) |
| `SagaPurgeBatchSize` | `int` | `500` | at least 1 | Saga tombstones deleted per run | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `ReceiverRestartMinDelay` | `TimeSpan` | `00:00:01` | above zero | First wait before replacing a dead receiver | [Consumer host](/guide/messaging/consumer-host) |
| `ReceiverRestartMaxDelay` | `TimeSpan` | `00:01:00` | at least `ReceiverRestartMinDelay` | Longest restart wait | [Consumer host](/guide/messaging/consumer-host) |
| `ReceiverHealthyAfter` | `TimeSpan` | `00:01:00` | zero or more | Run time after which the restart wait resets | [Consumer host](/guide/messaging/consumer-host) |

## SubscriptionOptions (Subscribe)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `MaxInFlight` | `int` | `1` | at least 1 | Messages handled at once | [Consumer host](/guide/messaging/consumer-host) |
| `OrderedByKey` | `bool` | `false` | needs a transport that can order | One message per ordering key at a time | [Ordered processing](/guide/messaging/ordered-processing) |
| `UseMessageStore` | `bool` | `true` | any | `false` for a consumer without a database | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| `Dedupe` | `IDedupeStrategy` | `DedupeStrategies.Inbox` | any | How duplicates are detected | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| `FailurePolicy` | `IFailurePolicy?` | `null` (exponential retry) | any | Decides retry or reject; when set, the three retry settings are ignored | [Error handling](/guide/handlers/error-handling) |
| `MaxDeliveryAttempts` | `int` | `5` | at least 1 | Delivery count at which a failing message is rejected | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `RetryBaseDelay` | `TimeSpan` | `00:00:01` | not negative | Delay after the first failure, doubled per delivery | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `RetryMaxDelay` | `TimeSpan` | `00:00:30` | not negative | Longest redelivery delay | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `CircuitBreaker` | `CircuitBreakerOptions?` | `null` (never pauses) | see below | Pauses receiving while handlers keep failing | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `OnSucceeded` | delegate | `null` | any | Hook after commit, before settlement | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `OnFailed` | delegate | `null` | any | Hook before a failed message is abandoned or rejected | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |
| `QuarantineRejected` | `bool` | `false` | needs a store with quarantine support | Parks every rejected message in the quarantine | [Quarantine](/guide/durability/quarantine) |
| `HookLeaseRenewInterval` | `TimeSpan` | `00:00:10` | above zero; well below the broker lock duration | Lease extension while a hook runs | [Consumer lifecycle](/guide/messaging/consumer-lifecycle) |

`MessageConsumerOptions` (used when you build a consumer by hand) has the same `UseMessageStore`, `Dedupe`, `FailurePolicy`, `MaxDeliveryAttempts`, `RetryBaseDelay`, `RetryMaxDelay`, `OnSucceeded`, `OnFailed`, `QuarantineRejected` and `HookLeaseRenewInterval` properties, plus `Name` (required), `WireProfile` (default CloudEvents) and `IsolateBatchFailures` (default `true`).

### CircuitBreakerOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `FailureRatio` | `double` | `0.5` | above 0, at most 1 (enforced) | Share of failed deliveries that pauses receiving | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `MinimumDeliveries` | `int` | `20` | at least 1 (enforced) | Deliveries needed before the ratio is looked at | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `SamplingDuration` | `TimeSpan` | `00:01:00` | above zero (enforced) | How far back deliveries count | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `BreakDuration` | `TimeSpan` | `00:00:30` | above zero (enforced) | How long receiving is paused | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |
| `ShouldCount` | `Func<Exception, bool>?` | `null` (all count) | any | Chooses the exceptions that count | [Consumer lifecycle](/guide/messaging/consumer-lifecycle#pause-during-an-outage) |

## BatchOptions (SubscribeBatch)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `MaxSize` | `int` | `100` | 1 or more (enforced) | Most messages in a batch | [Batch processing](/guide/messaging/batch-processing) |
| `MaxWait` | `TimeSpan` | `00:00:01` | above zero (enforced) | Longest a message waits for its batch to fill | [Batch processing](/guide/messaging/batch-processing) |
| `MaxConcurrentBatches` | `int` | `1` | 1 or more (enforced) | Batches handled at once | [Batch processing](/guide/messaging/batch-processing) |
| `IsolateFailures` | `bool` | `true` | any | Rerun a failed batch one message at a time | [Batch processing](/guide/messaging/batch-processing) |
| `LeaseRenewInterval` | `TimeSpan` | `00:00:10` | above zero (enforced) | Lease extension for messages held in a batch | [Batch processing](/guide/messaging/batch-processing) |

## RetentionOptions (UseRetention)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `SentOutbox` | `TimeSpan?` | `null` (keep all) | above zero (enforced) | Age at which sent outbox rows are deleted | [Retention](/guide/messaging/retention) |
| `Inbox` | `TimeSpan?` | `null` (keep all) | at least one hour (enforced) | Inbox dedupe window | [Retention](/guide/messaging/retention) |
| `ResolvedQuarantine` | `TimeSpan?` | `null` (keep all) | above zero (enforced) | Age at which resolved quarantine records are deleted | [Retention](/guide/messaging/retention) |
| `ExpiredReceipts` | `bool` | `true` | any | Deletes expired idempotency receipts | [Idempotency receipts](/guide/durability/idempotency-receipts) |
| `Interval` | `TimeSpan` | `00:05:00` | above zero (enforced) | Time between cycles | [Retention](/guide/messaging/retention) |
| `BatchSize` | `int` | `500` | 1 or more (enforced) | Rows per delete statement | [Retention](/guide/messaging/retention) |
| `MaxBatchesPerCycle` | `int` | `20` | 1 or more (enforced) | Batches per kind per cycle | [Retention](/guide/messaging/retention) |

## IdempotencyOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `DefaultWindow` | `TimeSpan` | `24:00:00` | above zero | Receipt lifetime after the work commits | [Idempotency receipts](/guide/durability/idempotency-receipts) |
| `ConcurrentWait` | `TimeSpan` | `00:00:10` | above zero | How long a duplicate waits for the first request | [Idempotency receipts](/guide/durability/idempotency-receipts) |

## SagaOptions and saga definitions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `ConflictRetries` | `int` | `3` | 0 or more | Inline reruns after an optimistic-concurrency conflict | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `NotFoundRetryWindow` | `TimeSpan` | `00:02:00` | not negative | How long a non-starter message with no instance is retried | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `RecentMessageIds` | `int` | `32` | at least 1 | Message IDs each instance remembers to drop duplicates | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `Retention` | `TimeSpan` | `7.00:00:00` | above zero; keep it at least the consumer dedupe window | Saga definition: how long a completed instance stays as a tombstone | [Lightweight sagas](/guide/messaging/lightweight-sagas) |
| `Timeout` | `TimeSpan?` | `null` | `null`, or above zero | Saga definition: the saga timeout | [Lightweight sagas](/guide/messaging/lightweight-sagas) |

## RecurringOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `TickInterval` | `TimeSpan` | `00:00:01` | above zero | Wait between ticks | [Scheduling](/guide/messaging/scheduling) |
| `MissedThreshold` | `TimeSpan` | `00:01:00` | not negative | Lateness after which an occurrence counts as missed | [Scheduling](/guide/messaging/scheduling) |
| `MaxSchedulesPerTick` | `int` | `100` | at least 1 | Due schedules of this service handled per tick | [Scheduling](/guide/messaging/scheduling) |

## PlainPropertiesOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `MessageIdProperty` | `string` | `MessageId` | any | Property holding the message ID | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `MessageTypeProperty` | `string` | `MessageType` | any | Property holding the contract wire name | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `CorrelationIdProperty` | `string` | `CorrelationId` | any | Correlation ID property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `CausationIdProperty` | `string` | `CausationId` | any | Causation ID property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `TimeProperty` | `string` | `Timestamp` | any | UTC creation time property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `ProducerProperty` | `string` | `Producer` | any | Producing system property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `ContractVersionProperty` | `string?` | `ContractVersion` | any | Contract version property; `null` neither writes nor reads | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `TenantProperty` | `string?` | `null` | any | Tenant property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `ClaimCheckProperty` | `string` | `ClaimCheck` | any | Claim check pointer; carried, never resolved | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `ProducerName` | `string?` | `null` | any | Value written to the producer property | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `UnknownProducer` | `string` | `unknown` | any | Source of a received message without a producer | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `DefaultContentType` | `string` | `application/json` | any | Media type when the broker gave none | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `WriteNativeProperties` | `bool` | `true` | any | Also writes the broker native fields | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `EmptyBodyAsObject` | `bool` | `false` | any | Treats a zero-byte body as `{}` | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `TypeSources` | `IList<TypeSource>` | type property, then native subject | any order | Where a received message's type is read from; a source with a different value is an error | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `BusinessKeyProperties` | `IList<string>` | empty | any | Property names that carry a business key on a received message; the first one present is used | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| `Limits` | `EnvelopeLimits` | `EnvelopeLimits.Default` | any | Most headers a received message may carry and the longest name and value; a message over a limit is refused | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |

## PostgreSqlStoreOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Schema` | `string` | the store default schema | plain identifier | Schema that holds the tables | [PostgreSQL message store](/guide/stores/postgresql-message-store) |

## InMemoryTransportOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `MaxMessageBytes` | `int` | `1048576` | at least 1 | Largest accepted message | [In-memory transport](/guide/transports/in-memory) |

## AzureServiceBusOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Topology` | `ServiceBusTopologyMode` | `Existing` | enum | `Existing` creates nothing and checks at startup | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `LockRenewInterval` | `TimeSpan` | `00:00:20` | below the lock duration (checked at startup) | Lock renewal interval | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `MaxLockRenewal` | `TimeSpan` | `00:30:00` | not below `LockRenewInterval` | Ceiling on renewing one message lock | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `LockDuration` | `TimeSpan` | `00:01:00` | 5 seconds to 5 minutes | Lock duration of created entities | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `MaxDeliveryCount` | `int` | `10` | at least 1 | Delivery count before dead-lettering, for created entities | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `DuplicateDetectionWindow` | `TimeSpan?` | `null` | `null`, or 20 seconds to 7 days | Duplicate detection of created entities | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `MaxMessageBytes` | `int` | `262144` | at least 1 | Largest message, declared in the capabilities | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `PrefetchCount` | `int` | `0` | 0 or more | Messages fetched ahead | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `ReceiveWait` | `TimeSpan` | `00:00:05` | above zero | Wait of one receive call | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `SessionIdleTimeout` | `TimeSpan` | `00:00:05` | above zero | Idle time before a session is released | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `MinFailureBackoff` | `TimeSpan` | `00:00:00.500` | above zero, not above `MaxFailureBackoff` | First wait after a failed receive | [Azure Service Bus](/guide/transports/azure-service-bus) |
| `MaxFailureBackoff` | `TimeSpan` | `00:00:30` | not below `MinFailureBackoff` | Longest wait after a failed receive | [Azure Service Bus](/guide/transports/azure-service-bus) |

## AzureEventHubsOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `StartFrom` | `EventHubsStartPosition` | `Earliest` | `Earliest`, `Latest` | Where a consumer group without a checkpoint starts | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `CheckpointInterval` | `TimeSpan` | `00:00:05` | Above 0 (enforced) | How often positions are saved | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `MaxUnsettledEvents` | `int` | 256 | 1 or more (enforced) | The most unsettled events held for each partition, and the largest batch | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `HandlerFailureDelay` | `TimeSpan` | `00:00:01` | 0 or more (enforced) | The wait after a handler threw before settling | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `MaxMessageBytes` | `int` | 1048576 | 1 or more (enforced) | The largest event | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `PrefetchCount` | `int` | 300 | 0 or more (enforced) | Events fetched ahead for each partition | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `LoadBalancingInterval` | `TimeSpan` | `00:00:30` | Above 0 (enforced) | How often partitions are renewed and taken over | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `PartitionOwnershipExpiration` | `TimeSpan` | `00:02:00` | At least twice `LoadBalancingInterval` (enforced) | How long a crashed instance keeps its partitions | [Azure Event Hubs](/guide/transports/azure-event-hubs) |
| `CreateCheckpointContainer` | `bool` | `false` | | Creates the checkpoint container when it is missing | [Azure Event Hubs](/guide/transports/azure-event-hubs) |

## AzureStorageQueuesOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `VisibilityTimeout` | `TimeSpan` | `00:00:30` | 1 second to 7 days | Message lease duration | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `MaxLeaseRenewal` | `TimeSpan` | `00:30:00` | not below `VisibilityTimeout` | Ceiling on renewing one lease | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `MinPollInterval` | `TimeSpan` | `00:00:00.100` | above zero, not above `MaxPollInterval` | First wait after an empty poll | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `MaxPollInterval` | `TimeSpan` | `00:00:02` | not below `MinPollInterval` | Longest wait after empty polls | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `CreateQueuesIfMissing` | `bool` | `true` | any | Creates missing queues; `false` fails at startup with the queue name | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `QueueNamePrefix` | `string` | empty | valid queue name part | Prefix put before every destination name | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `QueueNames` | `IDictionary<string, string>` | empty | valid queue names | Queue name per destination that cannot be a queue name as written; ignores `QueueNamePrefix` | [Azure Storage Queues](/guide/transports/azure-storage-queues) |
| `UndecodableMessageDelay` | `TimeSpan` | `01:00:00` | 1 second to 7 days | Delay of a message the adapter cannot decode | [Azure Storage Queues](/guide/transports/azure-storage-queues) |

## RabbitMqOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `Topology` | `RabbitMqTopologyMode` | `CreateMissing` | enum | `CreateMissing` declares queues, exchanges and retry queues; `Existing` only checks them; `ExistingUnchecked` checks nothing | [RabbitMQ](/guide/transports/rabbitmq) |
| `QueueType` | `RabbitMqQueueType` | `Quorum` | enum | Queue type declared in `CreateMissing` mode; `Classic` has no broker delivery count | [RabbitMQ](/guide/transports/rabbitmq) |
| `MaxMessageBytes` | `int` | `16777216` | 1024 or more | Largest message the transport accepts | [RabbitMQ](/guide/transports/rabbitmq) |
| `RetryDelays` | `IList<TimeSpan>` | 1 s, 5 s, 30 s, 2 min, 10 min, 1 h | whole milliseconds, increasing, at least one | Steps of the retry queues; a delay rounds up to the next step | [RabbitMQ](/guide/transports/rabbitmq) |
| `DeadLetterQueue` | `bool` | `true` | any | Keep rejected messages in `<queue>.dead`; `false` acknowledges and drops them | [RabbitMQ](/guide/transports/rabbitmq) |
| `HandlerFailureDelay` | `TimeSpan` | `00:00:01` | not negative | Wait before retrying a message whose handler threw before settling | [RabbitMQ](/guide/transports/rabbitmq) |
| `MaxHeldRetry` | `TimeSpan` | `00:20:00` | positive | Longest an ordered queue holds a message for a retry | [RabbitMQ](/guide/transports/rabbitmq) |

## KeyVaultKeyProviderOptions

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `CacheLifetime` | `TimeSpan` | `00:15:00` | at most 24 hours | Longest an unwrapped key stays in memory | [Key Vault](/guide/security/key-vault) |
| `CacheCapacity` | `int` | `64` | at most 4096 | Unwrapped keys held at once | [Key Vault](/guide/security/key-vault) |
| `UnwrapTimeout` | `TimeSpan` | `00:00:30` | above zero | Time one unwrap call may take | [Key Vault](/guide/security/key-vault) |
| `ManagedIdentityClientId` | `string?` | `null` | any | Client ID of a user-assigned managed identity | [Key Vault](/guide/security/key-vault) |
| `VerifyOnStartup` | `bool` | `true` | any | Fails host start unless the current key unwraps | [Key Vault](/guide/security/key-vault) |

## EntraAppOnlyOptions (AddSinewEntraAppOnly)

| Property | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `AllowedApplications` | `IList<string>` | empty | client IDs | App-only tokens from these applications map to a service caller | [Entra app-only callers](/guide/security/entra-app-only) |
| `ReportOnly` | `bool` | `false` | any | Logs and counts denials without enforcing | [Entra app-only callers](/guide/security/entra-app-only) |
