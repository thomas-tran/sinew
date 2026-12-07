# Transport SPI design

The transport SPI is the plug-in boundary between Sinew and a broker. An adapter moves envelopes and reports what its broker can do natively; the framework owns delivery guarantees and fills every gap from the service's database. Passing the conformance kit is what "pluggable" means.

::: info Settlement details
A settlement decision carries an optional description and properties (`IReceivedMessage.SettleAsync`, a default interface member). A transport that can store them overrides it; the in-memory transport does, Azure Storage Queues cannot. A lost lock during settlement is counted and logged, not thrown. See [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

## Responsibilities

- Define the contracts an adapter implements: `ITransport`, `ITransportSender`, `IReceiver`, and the callbacks it drives: `IMessageSink`, `IReceivedMessage`.
- Define `TransportCapabilities` precisely, so the host can decide at startup whether a route is served natively, served with a framework fallback, or refused.
- Map logical routes and subscriptions to physical topology, for provisioning in development and export for production.
- Specify the conformance kit every adapter must pass.

## Non-goals

- Deduplication, retries, ordering across competing consumers and dead-letter records are framework concerns. Adapters expose native features; they do not implement policy.
- Serialization. Adapters move bytes and headers; codecs are in [envelope and codecs](/design/envelope-and-codecs).
- Runtime plug-in loading. Adapters are NuGet packages referenced at build time, which keeps Native AOT and trimming working.

## Context

Adapters sit below the [relay](/design/relay) (senders) and the [consumer host](/design/consumer-host) (receivers) in the [component architecture](/diagrams/01-component-architecture.html). The user-facing view of each adapter is under [transports](/guide/transports/).

## Data structures and contracts

```csharp
public interface ITransport : IAsyncDisposable
{
    string Name { get; }                                   // configured name, e.g. "events"
    TransportCapabilities Capabilities { get; }            // may differ per mode (Kafka consumer vs share group)
    ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct);
    ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct);
    ValueTask ProvisionAsync(TopologyPlan plan, CancellationToken ct);   // development only
}

public interface ITransportSender
{
    // Returns when every envelope is accepted by the broker.
    // Throws SendBatchException(FailedIndexes) when some were not accepted and the adapter knows which.
    // Any other exception: outcome unknown for the whole batch.
    ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct);
}

public interface IReceiver : IAsyncDisposable
{
    ValueTask StartAsync(CancellationToken ct);
    ValueTask StopAsync(DrainOptions drain, CancellationToken ct);
}

public interface IMessageSink
{
    ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct);
}

public interface IReceivedMessage
{
    ValueTask CompleteAsync(CancellationToken ct);
    ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct);
    ValueTask RejectAsync(string reason, CancellationToken ct);
    ValueTask RenewLeaseAsync(CancellationToken ct);
}

public sealed record TransportCapabilities(
    SettlementModel Settlement, OrderingModel Ordering, bool NativeDeduplication, TimeSpan? DeduplicationWindow,
    bool NativeDelayedDelivery, TimeSpan? MaxDelay, bool NativeDeadLetter, bool LeaseRenewal,
    int MaxMessageBytes, bool BrokerSideFiltering, bool PerKeyOrderingAcrossConsumers);
```

Supporting types (added by this design; listed for API review):

```csharp
public enum SettlementModel { PerMessage, Offset, AtMostOnce }
public enum OrderingModel { None, PartitionKey, MessageGroup, SingleActiveConsumer }

public sealed record SenderDescriptor(
    string Route, string Destination, string? TopicTemplate, bool Ordered, int Shards,
    IReadOnlyDictionary<string, string> Settings);

public sealed record SubscriptionDescriptor(
    string Subscription, string Source, IReadOnlyList<string> TopicPatterns, bool Ordered,
    int? Shard, int MaxInFlight, ConsumerMode Mode, TimeSpan? HandlerTimeout,
    IReadOnlyDictionary<string, string> Settings);
public enum ConsumerMode { Competing, ConsumerGroup, ShareGroup, Broadcast }

public readonly record struct OutgoingEnvelope(
    Guid MessageId, string Type, string Source, string? Tenant, string? OrderingKey, string? Topic,
    DateTimeOffset? DeliverAt, DateTimeOffset? ExpiresAt, string ContentType,
    IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Payload);

public sealed class IncomingEnvelope
{
    public required IReadOnlyDictionary<string, string> Headers { get; init; }  // raw, not yet validated
    public required ReadOnlyMemory<byte> Payload { get; init; }                 // pooled; valid until settled
    public string? Partition { get; init; }
    public long? Offset { get; init; }
    public int DeliveryCount { get; init; }
    public DateTimeOffset? EnqueuedAt { get; init; }
    public required IReceivedMessage Received { get; init; }
}

public readonly record struct SettlementDecision(SettlementKind Kind, TimeSpan? Delay = null, string? Reason = null)
{
    public static SettlementDecision Complete => new(SettlementKind.Complete);
    public static SettlementDecision Deferred => new(SettlementKind.Deferred);   // host settles via IReceivedMessage
    public static SettlementDecision RetryLater(TimeSpan? delay) => new(SettlementKind.RetryLater, delay);
    public static SettlementDecision Reject(string reason) => new(SettlementKind.Reject, Reason: reason);
}
public enum SettlementKind { Complete, RetryLater, Reject, Deferred }

public sealed record DrainOptions(TimeSpan Timeout, bool RetryUnfinished = true);
public sealed class SendBatchException(IReadOnlyList<int> failedIndexes, Exception inner) : Exception(inner.Message, inner)
{ public IReadOnlyList<int> FailedIndexes { get; } = failedIndexes; }
```

Offset-based adapters also call the optional `IPartitionAwareSink` (`OnPartitionsAssignedAsync`, returning the start offset per partition, and `OnPartitionsRevokingAsync`), described in [consumer host](/design/consumer-host).

### Contract rules for adapters

1. **Bytes unchanged.** The payload is sent exactly as given. The consumer compares payload hashes; any transformation causes `IdConflict`.
2. **Headers.** Map envelope fields with the CloudEvents protocol binding for the broker (Kafka, AMQP, MQTT, HTTP). Put trace context in the broker's native W3C `traceparent` header.
3. **Prefix property** for ordered routes: if envelope i for key K is not accepted, no later envelope for K in that batch is accepted.
4. **Receive order.** `OnMessageAsync` calls for one partition, session or shard start in broker order. Concurrency up to `MaxInFlight` is allowed.
5. **Settle only on instruction.** Never auto-complete. A `Deferred` decision means the host settles later through `IReceivedMessage`.
6. **Back-pressure.** If `OnMessageAsync` has not completed, the adapter stops fetching more for that source (or pauses the partition) once `MaxInFlight` is reached.
7. **Honest capabilities.** Declare only what the conformance kit can verify.

### Capability semantics

| Field | Meaning | When false or null, the framework... |
|---|---|---|
| `Settlement` | `PerMessage`: complete, abandon and reject per message. `Offset`: position commits per partition. `AtMostOnce`: no acknowledgement | Uses offset trackers for `Offset`; allows only best-effort routes on `AtMostOnce` |
| `Ordering`, `PerKeyOrderingAcrossConsumers` | Whether the broker keeps per-key order, and whether it still holds with competing consumers | Uses sharded publishing (N destinations, one leased consumer each); refuses to start if neither works |
| `NativeDeduplication`, `DeduplicationWindow` | Broker drops duplicate sends within a window | Nothing: the consumer's dedupe record is always the authority; native dedupe only saves work |
| `NativeDelayedDelivery`, `MaxDelay` | Broker can hold a message until a time | Holds the message in the store's scheduled table until due, or until `due − MaxDelay` then hands off |
| `NativeDeadLetter` | Broker has a dead-letter destination | Records the message in quarantine (always) and acks it; native DLQ, when present, is a mirror |
| `LeaseRenewal` | Per-message lease can be extended | Warns at startup when a route's `[Timeout]` exceeds the lease |
| `MaxMessageBytes` | Largest accepted message including headers | Uses claim check above the limit |
| `BrokerSideFiltering` | Subscriptions can filter by topic | Filters in the consumer (every subscriber reads the whole family) |

### Startup capability check

For each route and subscription the host computes requirements from the manifest and configuration, then a plan:

1. Ordered route: native ordering with `PerKeyOrderingAcrossConsumers`, else sharded publishing (`.Sharded(n)`) with shard leases, else a startup error naming the route, the transport and the fix.
2. Delays and retries: native if `NativeDelayedDelivery` and the delay ≤ `MaxDelay`, else store.
3. Payload size: the codec's largest observed size is unknown at startup, so the relay checks per message and switches to claim check above `MaxMessageBytes`.
4. Topic patterns: broker filters if supported, else consumer-side filtering, reported as read amplification.
5. Share-group or other unordered modes with an ordered route: error.

The plan is printed by `dotnet sinew explain <MessageType>` and logged at startup.

## Capability matrix

Values are what each adapter reports. Numbers follow the architecture document and the transport pages; check them against your broker tier.

| Transport | Settlement | Ordering | Native dedupe | Max message |
|---|---|---|---|---|
| Azure Service Bus | PerMessage (peek-lock) | Sessions (`MessageGroup`, across consumers) | Yes, duplicate detection window (Standard, Premium) | 256 KB Standard; higher on Premium |
| RabbitMQ (quorum queues) | PerMessage (ack, nack) | Single active consumer per queue; consistent-hash exchange for shards | No (Streams have publisher dedupe; not used for queues) | Broker `max_message_size` |
| Kafka, consumer groups | Offset | Partition key (across consumers) | No business dedupe; idempotent producer only | ~1 MB default |
| Kafka, share groups (4.2+) | PerMessage (accept, release, reject, renew) | None | No | ~1 MB default |
| Amazon SQS (with SNS) | PerMessage | Standard: none. FIFO: `MessageGroupId` (across consumers) | FIFO: 5-minute deduplication window | SQS 1 MiB; SNS 256 KiB |
| Google Pub/Sub | PerMessage (ack, nack) | Ordering keys (when enabled on the subscription) | Exactly-once delivery subscriptions | 10 MB |
| Azure Event Hubs | Offset (checkpoint) | Partition key | No | 1 MB (Standard and above) |
| MQTT (deferred) | QoS 1: PerMessage; QoS 0: AtMostOnce | Per topic per session; none with shared subscriptions | No (QoS 2 is per hop) | Broker-dependent |
| Dapr pub/sub | PerMessage (success, retry, drop) | Component-dependent; reported as None | No | Component-dependent |
| Database queues | PerMessage (row lease) | Key-head claims (`PartitionKey`, across consumers) | Yes, unique message ID while retained | Configurable, default 1 MiB |

| Transport | Delay (max) | Dead letter | Lease renewal | Broker-side filtering |
|---|---|---|---|---|
| Azure Service Bus | Scheduled messages (no practical max) | Native DLQ | Yes (lock max 5 min, renewable) | Yes (correlation and SQL filters on `Subject`) |
| RabbitMQ | Quorum queues: native delayed messages (4.4), delayed retry (4.3); else TTL + dead-letter exchange | Dead-letter exchange | No (`consumer_timeout`, 30 min default) | Yes (topic exchange bindings) |
| Kafka, consumer groups | None | None | Not applicable (poll loop) | No |
| Kafka, share groups | None | DLQ topic (4.4+); none on Amazon MSK (Kafka ≤ 4.2) | Yes (record lock, 30 s default) | No |
| Amazon SQS (with SNS) | `DelaySeconds` ≤ 15 min (queue-level only on FIFO) | Redrive policy (native DLQ) | Yes (visibility timeout up to 12 h) | Yes (SNS filter policies) |
| Google Pub/Sub | None (nack back-off only) | Dead-letter topics | Yes (ack deadline extension) | Yes (attribute filters) |
| Azure Event Hubs | None | None | Not applicable | No |
| MQTT (deferred) | None | None | No | Yes (`+`, `#` wildcards) |
| Dapr pub/sub | Component-dependent; reported as none | Dead-letter topic in the subscription | No | Routing rules in the sidecar |
| Database queues | Native (`visible_at`), no max | Quarantine table | Yes (extend row lease) | Yes (topic predicate) |

### Adapter notes

**Azure Service Bus.** Ordered routes use sessions with session ID = ordering key (or shard). Topics map to one Service Bus topic per message family, with the resolved topic in `Subject` and subscription filters. Duplicate detection is enabled when the entity supports it and is reported with its configured window. The emulator caps messages at 256 KB and has no Entra ID, so claim-check and identity paths are tested against real Service Bus.

**RabbitMQ.** The adapter targets quorum queues. RabbitMQ 4.3 adds delayed retry and 4.4 adds native delayed messages on quorum queues; the adapter reports `NativeDelayedDelivery` only on 4.4+ brokers, detected at connection time. The delayed-message exchange plugin is archived and not used. Classic and quorum queues have no per-key order across competing consumers, so ordered routes use single active consumer per shard queue with `.Sharded(n)`. Amazon MQ for RabbitMQ offers 4.x only on m7g instance types and has no streams support, so stream-based features are unavailable there.

**Kafka.** The adapter supports two modes per route and reports different capabilities for each. Consumer groups give per-key order and suit integration events such as `OrderPlaced`; dedupe is the offset checkpoint at T3–T4. Share groups (KIP-932, production-ready since 4.2) turn a topic into a work queue with per-record settlement, a delivery count, a DLQ topic from 4.4 and more consumers than partitions, but no ordering, so they need inbox dedupe. Amazon MSK supports Kafka 4.2 share groups on Standard brokers only (not Express); the adapter detects the broker version and fails startup for share-group routes on unsupported clusters. MSK has no share-group dead-letter topic (that needs 4.4), so on MSK the store's quarantine is the only dead-letter record and the adapter reports `NativeDeadLetter = false` for share-group routes. Google's Managed Service for Apache Kafka runs 3.7.1, so it has no share groups. Event Hubs' Kafka endpoint and Google Managed Kafka are used through the same adapter with consumer groups. Kafka transactions (Kafka to Kafka) are used only to save work; they do not cover the database.

**Amazon SQS and SNS.** Publishing to a topic goes through SNS (256 KiB limit) with filter policies; point-to-point commands go straight to SQS (1 MiB). FIFO queues give per-group order with `MessageGroupId` = ordering key and a 5-minute deduplication window (deduplication ID = message ID). Standard queues have no order; fair queues (standard queues that use message group IDs) reduce noisy-neighbour dwell time per tenant but do not order, so the adapter sets the group ID to the tenant on standard queues when tenancy is enabled. Visibility timeout can be extended up to 12 hours. `DelaySeconds` is limited to 15 minutes and is queue-level only on FIFO queues, so longer or per-message FIFO delays stay in the store.

**Google Pub/Sub.** Ordering keys give per-key order when the subscription enables message ordering. Exactly-once delivery subscriptions reduce redelivery but are not the dedupe authority. There is no native delayed delivery; nack back-off is retry pacing only.

**Azure Event Hubs.** Offset-based, with checkpoints in the service's store under the offset-checkpoint strategy (the blob checkpoint store is not used for dedupe). No DLQ and no delay.

**MQTT (deferred).** The adapter is designed but deferred (architecture section 18.1); the native adapters at general availability are Service Bus, Event Hubs, RabbitMQ, Kafka, SQS/SNS, Pub/Sub, Dapr, database queues, in-memory and durable-local. When built, it serves IoT telemetry and device commands. QoS 1 is the minimum for durable routes; QoS 0 maps to `AtMostOnce` and allows only best-effort routes. Shared subscriptions give competing consumers without order. Topics map to paths (`pricing/au/electronics`). A topic per tenant is acceptable here, unlike other brokers.

**Dapr.** Gives access to every broker Dapr supports and lets non-.NET services join through their own sidecars. Capabilities vary by component, so the adapter reports conservative values (no ordering, no native delay) unless the component's metadata declares otherwise in configuration.

**Database queues.** PostgreSQL or SQL Server tables for T1 services without a broker: `FOR UPDATE SKIP LOCKED` (PostgreSQL, with `LISTEN/NOTIFY` wake-up) or `UPDLOCK, READPAST, ROWLOCK` (SQL Server). Ordered routes claim only the lowest-`seq` row per key, so order holds across competing consumers.

## Algorithms

### Topology: provisioning versus export

1. The manifest yields a logical `TopologyPlan`: destinations per route (with shard count), subscriptions per consumer (with topic patterns, sessions, partitions), DLQs and per-instance broadcast subscriptions.
2. **Development:** the host calls `ProvisionAsync(plan)` when `Topology:AutoProvision` is true. It is idempotent and creates only missing entities. The host refuses to call it when the environment is `Production` unless `Topology:AllowProvisioningInProduction` is set.
3. **Production:** `dotnet sinew topology --format bicep|terraform` exports the same plan for review and deployment.
4. **Verification at startup:** `CreateSenderAsync` and `CreateReceiverAsync` check read-only that the entity exists with compatible settings (sessions enabled, partition count ≥ shard count, lock duration, DLQ). A mismatch fails startup with the entity name and the expected setting.

### Writing a new adapter

1. Map the broker's model to `SettlementModel` and `OrderingModel`. If it has no acknowledgement, only best-effort routes are possible.
2. Implement `ITransportSender` with the broker's batch API. Report per-envelope failures through `SendBatchException` and guarantee the prefix property for ordered routes.
3. Implement `IReceiver` with bounded prefetch, ordered `OnMessageAsync` starts, back-pressure and `StopAsync` drain.
4. Implement `IReceivedMessage` over the broker's settlement calls. If there is no native DLQ, `RejectAsync` acknowledges (the host has already written quarantine).
5. Map CloudEvents attributes and `traceparent` to native headers; add an interop test with a non-.NET client.
6. Declare `TransportCapabilities`; detect version-dependent features at connection time.
7. Implement `ProvisionAsync` and the topology exporter for the plan.
8. Add `UseXxx` configuration extensions and an appsettings provider name.
9. Run the conformance kit against a real broker (or an emulator, plus real-broker runs for features the emulator lacks) on both `net10.0` and `net11.0`, and under Native AOT.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Send outcome unknown (timeout) | Exception other than `SendBatchException` | Relay resends the whole batch | No loss; duplicates handled by consumer |
| Partial batch failure | `SendBatchException` | Relay marks accepted rows only | Prefix property per key |
| Adapter declares a capability it lacks | Conformance case CK-T21 | Adapter fails certification | Capabilities are trustworthy |
| Lease cannot be renewed | `RenewLeaseAsync` throws | Host cancels handler | No settle without commit |
| Topology mismatch in production | Verification in `Create*Async` | Startup fails with the entity and setting | No silent misrouting |
| Broker version lacks a feature (share groups, native delay) | Detection at connect | Capability not reported; framework fallback or startup error | Behaviour identical across brokers |

## Performance considerations

- Senders must use the broker's batch API and pooled buffers; no per-message allocation beyond the broker client's own.
- Receivers expose payloads as pooled memory valid until settlement; the host copies only when it must persist to the parked table.
- Header mapping is precomputed per route (static header names and values interned).
- Adapters should prefer connection reuse per transport instance; there is no shared connection across transports, so there is no central chokepoint.

## Configuration

| Key | Default | Notes |
|---|---|---|
| `Transports:<name>:Provider` | none (required) | Provider names in [configuration reference](/reference/configuration) |
| `Transports:<name>:ConnectionStringName` | none | Or identity-based settings ([security](/design/security)) |
| `Transports:<name>:Prefetch` | 2 × `MaxInFlight` | |
| `Transports:<name>:Kafka:Mode` | `ConsumerGroup` | Per route: `ConsumerGroup` or `ShareGroup` |
| `Topology:AutoProvision` | `true` in Development, otherwise `false` | |
| `Topology:AllowProvisioningInProduction` | `false` | |

## Observability

Adapters emit broker client metrics through the standard OpenTelemetry messaging conventions (`messaging.system`, `messaging.destination.name`, `messaging.operation`) and report `sinew.transport.send.errors`, `sinew.transport.receive.errors` and `sinew.transport.capability` (one gauge per declared capability, for dashboards). Startup logs the capability plan per route.

## Testing

The conformance kit has a transport part and a store part; [testing strategy](/design/testing-strategy) lists both. Transport cases:

| ID | Case | Applies when |
|---|---|---|
| CK-T01 | Envelope round trip: CloudEvents attributes, extensions, `traceparent`, payload bytes unchanged | Always |
| CK-T02 | Batch send and batch consume, including a batch at the size limit | Always |
| CK-T03 | Message at `MaxMessageBytes` succeeds; above it goes through claim check | Always |
| CK-T04 | `Complete`, `RetryLater` (not before the delay), `Reject` (native DLQ or quarantine mirror) | Always |
| CK-T05 | Consumer killed before settle: redelivered with the same ID and higher delivery count | Always |
| CK-T06 | Handler running 3× the lease completes without redelivery | `LeaseRenewal` |
| CK-T07 | Renewal blocked: handler cancelled, redelivered, one effect | `LeaseRenewal` |
| CK-T08 | 10,000 messages over 1,000 keys with key-parallel consumers: no per-key inversion | Ordering advertised or sharded |
| CK-T09 | Ordering under retry and parking | Ordered routes |
| CK-T10 | Scale out and in during traffic: drain handoff, late commit fenced, no inversion, no duplicate effect | Always |
| CK-T11 | Duplicate send within the window delivered once | `NativeDeduplication` |
| CK-T12 | Delay accuracy; delay above `MaxDelay` held in the store | `NativeDelayedDelivery` |
| CK-T13 | Topic routing and wildcard filtering (broker-side or consumer-side) | Topic routes |
| CK-T14 | Broadcast reaches every live instance; at most once (a broadcast type with no handler fails the build, SNW0003) | Broadcast |
| CK-T15 | Restart resumes from watermark and skips completed offsets | `Offset` |
| CK-T16 | Slow handler: memory bounded, receive paused, nothing lost | Always |
| CK-T17 | Graceful shutdown drains within the timeout | Always |
| CK-T18 | Broker down for 60 s: relay backs off and recovers with no loss | Always |
| CK-T19 | Hostile ingress: oversized, deep, unknown type, missing attributes, forged tenant | Always |
| CK-T20 | CloudEvents binding readable and writable by a non-.NET client | Always |
| CK-T21 | Every declared capability is probed and holds | Always |
| CK-T22 | Replay and redrive require authorization | Always |
| CK-T23 | Provisioning matches the plan; export matches; verification fails on mismatch | Always |

## Open questions

- Topic templates on Kafka: header filtering or one topic per value (architecture section 19).
- Native adapters or bridges per transport (Dapr, Wolverine) for SQS/SNS, Pub/Sub and NATS, decided from conformance and performance data.
- Whether `TransportCapabilities` needs a `MaxBatchBytes` field, or whether senders split batches internally.
