---
title: Envelope and codecs design
description: Design of the envelope, its header mappings, payload hashing, the contract allowlist and message IDs.
type: design
area: messaging
verified: af13b92
---

# Envelope and codecs design

::: info Status
Built and tested in memory: the CloudEvents envelope and its stored JSON form, `ce_*` header mapping, string message IDs, XxHash128 payload hashing, the contract allowlist, receiver checks, header limits, payload encryption and the wire profile abstraction. Not built: the compact binary envelope, codecs other than System.Text.Json, automatic claim check, upcasting. Sections about those are design intent and were not verified against the code. Where this page and [envelope and contracts](/guide/messaging/envelope-and-contracts) differ, the guide and the code win. Decision records: [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR M6](/adr/M6-message-encryption).
:::

Every durable message travels as an envelope (CloudEvents 1.0 attributes plus Sinew extensions) and a payload (bytes produced once by a codec at staging and never re-serialized). This page defines the envelope fields, their mapping to each transport's headers, the compact binary envelope, payload hashing, the contract allowlist, size limits with claim-check thresholds, and message IDs. The user-facing view is in [headers and metadata](/guide/messaging/headers-and-metadata).

## Responsibilities

- Define the logical envelope and its versioning.
- Map the envelope to broker headers using the CloudEvents protocol bindings where they exist, so non-.NET services can read it.
- Provide a compact binary envelope for high-volume telemetry routes.
- Encode payloads once with pooled buffers; hash the stored bytes for ID-conflict detection.
- Resolve the wire type from an allowlist before any deserialization; enforce size and depth limits.
- Decide claim check at staging from transport and store limits.

## Non-goals

- Schema registry management. Avro and Protobuf codecs integrate with a registry; they do not run one.
- Broker-specific features beyond mapping (sessions, filters, topology): those are adapter concerns in [transport SPI](/design/transport-spi).
- Encryption key management. `[Encrypted]` uses the KMS integration described in [encryption](/guide/security/encryption); this page only fixes where the encryption fields travel.

## Context

The envelope is built by the dispatcher when a message is staged ([dispatcher and pipeline](/design/dispatcher-and-pipeline)), stored in the outbox row's `envelope` column ([message store schema](/design/message-store-schema)), mapped to headers by the transport adapter when the [relay](/design/relay) sends it, and parsed and validated by the [consumer host](/design/consumer-host) before anything else happens.

## Data structures

### Envelope fields

| Field | CloudEvents | Example | Rules |
|---|---|---|---|
| `id` | Required | `0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d` | Text of up to 128 characters. A UUIDv7 string by default, assigned at staging, never regenerated (built: IDs are strings, see [ADR M8](/adr/M8-string-identity-and-wire-profiles)) |
| `source` | Required | `/services/orders` | `/services/{ServiceName}`; `ServiceName` defaults to the entry assembly name |
| `specversion` | Required | `1.0` | Always `1.0` |
| `type` | Required | `orders.order-placed` | The `[Message]` wire name. Never a CLR type name |
| `time` | Optional (always set) | `2026-12-05T10:15:30.123Z` | Staging time, UTC, millisecond precision |
| `dataschema` | Optional (always set) | `urn:sinew:contract:orders.order-placed:1` | Wire name and contract version; selects the reader |
| `datacontenttype` | Optional (always set) | `application/json` | Codec: `application/json`, `application/x-protobuf`, `application/msgpack`, `avro/binary` |
| `subject` | Optional | `pricing.au.electronics` | Resolved topic, when the message has one |
| `correlationid` | Extension | UUIDv7 | Business flow; copied from the incoming message or request |
| `causationid` | Extension | UUIDv7 | ID of the message (or request) that caused this one |
| `tenant` | Extension | `seller-42` | From the caller context; validated by the receiver |
| `orderingkey` | Extension | `0192f3c1...` | Resolved ordering key, tenant-prefixed internally for sharding but sent as the plain key |
| `expiresat` | Extension | `2026-12-05T10:20:30Z` | Absolute expiry from `[Expires]` or `PublishOptions.ExpiresIn` |
| `originregion` | Extension | `australiaeast` | Producing region; replication loop guard |
| `cell` | Extension | `cell-3` | Producing cell |
| `replyto` | Extension | Reply address | Only on `RequestAsync` requests |
| `originsub` | Extension | `c-8a1f` | Originating user subject, for consumer audit only (`Envelope:PropagateOriginSubject`) |
| `claimcheck` | Extension | `https://.../seller-42/2026/12/05/0192f3c1...;sha256=...;len=4194304` | Blob reference, SHA-256 of the stored bytes and length |
| `sinewencalg`, `sinewenckeyid`, `sinewencver` | Extension | `A256GCM`; `orders-2026-12`; `2` | Built (ADR [M6](/adr/M6-message-encryption)). Present together, only on encrypted messages: algorithm, key ID, scheme version (written as 2; 1 is still read). The wrapped-data-key attributes `encdek` and `enckek` of the earlier design are not built |
| `signature` | Extension | Detached JWS | Optional producer signature |
| `sinewenvversion` | Extension | `1`, or `2` when the payload is encrypted | Envelope format version ([versioning](/design/versioning-and-compatibility)). A reader that predates encryption refuses `2` |

Not in the envelope: the deadline (never propagated, [ADR-005](/design/#architecture-decision-records)), the attempt count (a property of the delivery, not the message), credentials of any kind.

Trace context (`traceparent`, `tracestate`) and W3C `baggage` travel in each transport's native headers, not as CloudEvents extensions. Allowlisted propagated headers (`o.Propagate.Headers("x-channel")`) travel as plain headers next to the envelope.

**Invariants**
- Unknown extensions are ignored by readers, as CloudEvents requires. Adding an optional extension is never a breaking change.
- A reader rejects an envelope that lacks any required attribute (`InvalidEnvelope`).
- The envelope never contains a CLR type name, assembly name or anything a reader would use to load a type.

### Logical model

```csharp
public readonly struct EnvelopeHeader
{
    public Guid Id { get; init; }
    public string Source { get; init; }
    public ContractKey Contract { get; init; }          // (wire name, version), from type + dataschema
    public DateTimeOffset Time { get; init; }
    public ContentTypeCode ContentType { get; init; }
    public string? Subject { get; init; }
    public Guid? CorrelationId { get; init; }
    public Guid? CausationId { get; init; }
    public string? Tenant { get; init; }
    public string? OrderingKey { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public ExtensionSet Extensions { get; init; }      // remaining extensions, lazily decoded
}
```

The outbox `envelope` column stores the header in the compact binary encoding below (regardless of the wire format used later), so the relay maps it to headers without parsing JSON.

## Algorithms

### Header mapping per transport

| Transport | CloudEvents attributes and extensions | Native properties used | Notes |
|---|---|---|---|
| Kafka (and Event Hubs Kafka endpoint) | Kafka binding, binary mode: headers `ce_id`, `ce_source`, `ce_specversion`, `ce_type`, `ce_time`, `ce_dataschema`, `ce_subject`, `ce_tenant`, `ce_correlationid`, ... | `content-type` header; record key = `orderingkey` (UTF-8) | No header count limit; headers count toward the record size |
| Azure Service Bus | AMQP binding: application properties with the `cloudEvents_` prefix (readers also accept `cloudEvents:`) | `MessageId` = `id`; `SessionId` = `orderingkey` on session entities; `Subject` = `subject`; `ContentType`; `CorrelationId` = `correlationid`; `ScheduledEnqueueTime` for the final scheduling hop | Native `TimeToLive` is not set from `expiresat`: expiry is checked by the consumer so expired messages reach quarantine, not a silent broker drop |
| Azure Event Hubs (AMQP) | Application properties with the `cloudEvents_` prefix | Partition key = `orderingkey`; `MessageId`; `ContentType` | Compact envelope available (below) |
| RabbitMQ | Headers table with the `cloudEvents_` prefix (AMQP binding conventions) | `message-id`, `content-type`, `correlation-id`, `timestamp`, `app-id` = `source`; routing key = resolved topic or destination; consistent-hash header = `orderingkey` on sharded routes | `expiration` is not set, for the same reason as Service Bus |
| Amazon SQS / SNS | See the 10-attribute budget below | FIFO: `MessageGroupId` = `orderingkey`, `MessageDeduplicationId` = `id`; standard queues ignore both | SNS subscriptions must use raw delivery, or the body (and its hash) would change |
| Google Pub/Sub | Attributes with the `ce-` prefix | `orderingKey` = `orderingkey` | 100 attributes per message; keys up to 256 bytes and values up to 1,024 bytes, so propagated headers longer than that are rejected at publish |
| MQTT 5 (adapter deferred) | MQTT binding: user properties named as the attributes, unprefixed | Content Type property; topic path from `subject` (`pricing/au/electronics`) | Message Expiry Interval not set |
| Dapr | Structured CloudEvent; Sinew extensions as extension attributes; topic in `subject` | Pub/sub component metadata | The payload is sent as `data_base64` so the delivered bytes are identical to the stored bytes |
| Database queues | Columns of the queue table | — | No mapping needed |

**SQS 10-attribute budget.** SQS accepts at most 10 message attributes, and SNS raw delivery to SQS is bound by the same limit. The adapter spends them as follows:

| Attribute | Content | Why separate |
|---|---|---|
| `ce_type` | Wire name | SNS filter policies by message type |
| `ce_tenant` | Tenant | Per-tenant filter policies and fair queues |
| `traceparent` | W3C trace context | Read by tracing tools without parsing |
| `topic`, `topic_1`, `topic_2`, `topic_3` | Resolved topic and its first three levels | Topic filter policies ([topics](/guide/messaging/topics-and-broadcast)); only when the message has a topic |
| `ce_envelope` | JSON object with every other attribute and extension (`id`, `source`, `specversion`, `time`, `dataschema`, `datacontenttype`, `subject`, `correlationid`, `causationid`, `orderingkey`, `expiresat`, ...) plus `tracestate` and `baggage` | Packs the rest into one attribute; readable by any JSON parser |

That leaves two attributes for allowlisted propagated headers that subscribers filter on; any further propagated headers go into `ce_envelope`. Readers on other platforms parse `ce_envelope` as the CloudEvents JSON format without `data`.

### Compact binary envelope

Telemetry routes at T4 (clickstream, IoT telemetry) can use a compact envelope to save bytes: `Envelope:CompactRoutes` lists route patterns. The compact header travels in one binary header (`sinew-env` on Kafka, an application property of type binary on Event Hubs and Service Bus); the payload stays in the message body unchanged, so payload hashing is identical in both formats. `traceparent` stays in its native header.

Layout, version 1, little-endian integers:

| Offset | Size | Field |
|---|---|---|
| 0 | 2 | Magic `0x49 0x44` (`ID`) |
| 2 | 1 | Format version (`1`) |
| 3 | 1 | Flags: bit 0 tenant, 1 ordering key, 2 expiry, 3 correlation ID, 4 causation ID, 5 subject, 6 encrypted, 7 extension section present |
| 4 | 16 | `id`, UUID bytes in RFC 9562 (big-endian) order |
| 20 | 4 | Type key: `XxHash32` of UTF-8 `"{wire name}:{version}"` |
| 24 | 8 | `time`, Unix milliseconds (int64) |
| 32 | 1 | Content type code (`0` JSON, `1` Protobuf, `2` MessagePack, `3` Avro) |
| 33 | var | Optional fields in flag-bit order: tenant (varint length + UTF-8), ordering key (varint length + UTF-8; length 0 means "use the transport key"), expiry (int64 ms), correlation ID (16), causation ID (16), subject (varint length + UTF-8) |
| — | var | Extension section: varint count, then `(varint tag, varint length, bytes)` entries. Tags: 1 `source`, 2 `originregion`, 3 `cell`, 4 `claimcheck`, 5 `encdek`, 6 `enckek`, 7 `replyto`, 8 `originsub`, 9 propagated header (`name\0value`), 10 `signature`. Tags 64 and above reserved. Unknown tags are skipped |

A typical telemetry event with tenant and ordering key carries about 60 bytes of envelope instead of roughly 300 to 400 bytes of CloudEvents headers. The `source` is omitted when the receiver can infer it from the route; `dataschema` is replaced by the type key.

**Type key collisions.** A 32-bit hash can collide. The generator checks every contract in the known set, and the receiving host checks its allowlist at startup; a collision between two allowlisted contracts is a build or startup error, resolved by renaming or versioning one contract. The outbox stores the compact encoding with the full wire name in the extension section, so the relay can always emit full CloudEvents headers for non-compact routes.

### Payload encoding

1. The codec writes into a pooled `IBufferWriter<byte>` (`ArrayPool<byte>` segments). JSON uses the generated `JsonTypeInfo<T>`; other codecs come from `Sinew.Codecs.*`.
2. Encrypted contracts (built, ADR [M6](/adr/M6-message-encryption)): the encoded bytes are encrypted with AES-256-GCM under the key the key provider names as current, with a random 96-bit nonce; the payload becomes `nonce || ciphertext || tag`. The associated data binds key ID, algorithm, scheme version, message ID (as text), contract name and version, tenant and, from scheme version 2, the expiry, length-prefixed, so a ciphertext cannot be moved to another envelope and its expiry cannot be changed or removed. The key ID, algorithm and scheme version go into `sinewenckeyid`, `sinewencalg` and `sinewencver`. The `[Encrypted]` attribute and a wrapped data key in every message (`encdek`, `enckek`) are planned, not built.
3. Claim check (below) replaces the body with a reference if the result is too large.
4. The bytes are hashed, written to the outbox, and never touched again. The relay sends exactly these bytes.

```csharp
public interface IContractCodec<T>
{
    ContentTypeCode ContentType { get; }
    void Encode(T message, IBufferWriter<byte> output);
    T Decode(ReadOnlySequence<byte> payload, in DecodeLimits limits);
}
```

### Payload hashing

| Hash | Over | Algorithm | Used for |
|---|---|---|---|
| Payload hash | The stored payload bytes (after encoding and encryption; for claim-checked messages, the blob bytes) | `XxHash128` (16 bytes) | Outbox `payload_hash`, inbox `payload_hash`, `IdConflict` detection |
| Claim-check hash | The blob bytes | SHA-256 | Integrity of the blob, which crosses a separate trust boundary |
| Request hash | Canonical serialized command | SHA-256 | Idempotency receipts ([dispatcher and pipeline](/design/dispatcher-and-pipeline)) |

The payload hash is non-cryptographic on purpose. It detects a producer that reuses an ID with different content, which is a bug, not an attack: a producer able to forge a collision can already publish to the destination. It is 16 bytes per inbox row and runs at memory bandwidth. Where content crosses a trust boundary (blob storage), SHA-256 is used.

Invariant: a message ID never carries two different payloads. The consumer compares the hash of the received bytes with the inbox row's hash for that ID; a mismatch quarantines the message as `IdConflict`. The offset-checkpoint and idempotent-handler strategies record no per-message hash, so they cannot detect ID reuse; this is a documented limit of those strategies.

### Receiving: allowlist and limits

The receive-side codec steps run in this order, before the handler and before any type is instantiated:

1. **Size.** Reject if the message exceeds `Codecs:MaxPayloadBytes` (default: the transport's `MaxMessageBytes`) or, for claim-checked messages, if the declared length exceeds `ClaimCheck:MaxBytes`. Reason `Oversize`.
2. **Envelope.** Parse headers; required attributes present and well-formed; envelope version supported. Reason `InvalidEnvelope`.
3. **Contract.** Look up (`type`, version from `dataschema`) in the host's generated allowlist, a `FrozenDictionary<ContractKey, ContractEntry>`. Miss: reason `UnknownContract`, payload never parsed. When `dataschema` is missing (some non-.NET producers) and exactly one version of the type is allowlisted, that version is used; otherwise `UnknownContract`.
4. **Content type.** The contract must have a codec for `datacontenttype`. Reason `UnsupportedContentType`.
5. **Expiry.** `expiresat` in the past: reason `Expired`.
6. **Claim check.** Download, check length and SHA-256. Reasons `ClaimCheckMissing`, `ClaimCheckMismatch`.
7. **Decrypt.** Unwrap the data key (cached per tenant), decrypt, verify the tag. Reason `DecryptFailed`.
8. **Decode** with `DecodeLimits`: maximum depth `Codecs:MaxDepth` (32), maximum string and collection lengths. Reason `DecodeFailed`.

The consumer host interleaves its own steps (tenant check, dedupe, which can run on raw bytes before decoding) as described in [consumer host](/design/consumer-host). Every rejection is a quarantine with the reason code, never a silent drop.

### Size limits and claim-check thresholds

The claim-check threshold is the transport's limit minus `ClaimCheck:HeaderReserveBytes` (16 KiB), so headers and encryption overhead fit. For stores with item size limits, the store limit also applies, because the outbox row must fit in one item.

| Transport | Broker limit | Default threshold |
|---|---|---|
| Kafka | About 1 MB by default (`message.max.bytes`); per-topic `max.message.bytes` | Topic's configured maximum − reserve |
| Azure Service Bus | 256 KB Standard; Premium 1 MB by default, configurable up to 100 MB | Entity's configured maximum − reserve |
| Azure Event Hubs | 1 MB | 1 MB − reserve |
| Amazon SQS | 1 MiB | 1 MiB − reserve |
| Amazon SNS | 256 KiB by default, configurable to 1 MiB | Topic's configured size − reserve |
| Google Pub/Sub | 10 MB | 10 MB − reserve |
| RabbitMQ | `max_message_size`, 16 MiB by default in 4.x | Configured maximum − reserve |
| Dapr | Depends on the underlying component | Set per transport ([Dapr](/guide/transports/dapr)) |
| Database queues | Store-dependent | `16 MiB` (configurable) |

| Store | Item limit | Effect |
|---|---|---|
| Cosmos DB | 2 MB per item, 2 MB per transactional batch | Threshold = min(transport threshold, item limit − 64 KiB for document overhead); base64 encoding of the payload counts |
| DynamoDB | 400 KB per item; 4 MB per transaction | Threshold = min(transport threshold, 350 KB) |
| PostgreSQL, SQL Server | No practical limit | Transport threshold only |

Claim check is decided **at staging**: the body is uploaded before the outbox row is written, under `{tenant}/{yyyy}/{MM}/{dd}/{messageId}`. A rolled-back transaction leaves an orphan blob, which the storage lifecycle rule removes by age; the framework never deletes blobs after consumption, because several subscribers and later replays may read them. If the relay finds at send time that a message plus headers still exceeds the broker's limit (for example, a broker limit lowered after staging), the row is quarantined with reason `Oversize` and an alert fires.

### Message IDs

- Generated with `Guid.CreateVersion7(timeProvider.GetUtcNow())` at staging, so tests control the timestamp.
- Written as the canonical 36-character string in CloudEvents headers and as RFC 9562 big-endian bytes in binary encodings (`Guid.TryWriteBytes(span, bigEndian: true, out _)`).
- **Index locality.** PostgreSQL compares `uuid` values bytewise, so UUIDv7 values sort by time. SQL Server orders `uniqueidentifier` by its last six bytes first, which destroys the time ordering, so SQL Server tables store IDs as `binary(16)` in big-endian order ([message store schema](/design/message-store-schema)).
- **Not an ordering primitive.** `Guid.CreateVersion7` does not guarantee monotonic values within one millisecond. Correct ordering always comes from the outbox `seq`, broker offsets or the change log, never from comparing IDs.
- **Timestamp use.** The inbox derives its time partition from the ID's embedded timestamp, so redeliveries of one message always land in the same partition.
- **Foreign IDs.** CloudEvents allows any string ID. A non-UUID ID from a non-.NET producer is mapped to a deterministic name-based UUID over (`source`, `id`), so `IMessageContext.MessageId` stays a `Guid`, and the inbox keys it in the business-key table.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Producer reuses an ID with different content | Inbox hash mismatch | Quarantine `IdConflict` | An ID never carries two payloads |
| Unknown type or version | Allowlist miss | Quarantine `UnknownContract`; payload not parsed | No type is resolved from the wire |
| Oversized or deeply nested payload | Size check; decode limits | Quarantine `Oversize` or `DecodeFailed` | Limits enforced before deserialization |
| Claim-check blob deleted early or tampered | Download fails; SHA-256 mismatch | Quarantine `ClaimCheckMissing` or `ClaimCheckMismatch` | Handlers never see unverified blob content |
| Broker or proxy rewrites the body | Hash differs on redelivery | `IdConflict` on the duplicate | Bytes are compared, not parsed values |
| Type key collision | Build or startup check | Error; rename or version | Compact keys are unambiguous |
| Readers older than a new envelope extension | Unknown extension | Ignored | Optional extensions are non-breaking |

## Performance considerations

- One serialization per message, into pooled buffers; the relay never re-serializes.
- Header mapping reads the compact stored header; no JSON parsing on the relay path.
- `XxHash128` hashing is negligible next to serialization.
- The compact envelope cuts per-message header bytes by roughly 5x on telemetry routes, which matters for Event Hubs throughput units and Kafka storage at T4.
- Allowlist lookup is a frozen-dictionary probe on a struct key.

## Configuration

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `ServiceName` | Entry assembly name | Used in `source` (`/services/{ServiceName}`) |
| `Envelope:CompactRoutes` | `[]` | Route patterns that use the compact envelope |
| `Envelope:WriteVersion` | Current major's baseline | Envelope version written; see [versioning](/design/versioning-and-compatibility) |
| `Envelope:PropagateOriginSubject` | `true` | Include `originsub` |
| `Codecs:MaxPayloadBytes` | Transport `MaxMessageBytes` | Receive-side size limit |
| `Codecs:MaxDepth` | `32` | Maximum nesting depth when decoding |
| `ClaimCheck:HeaderReserveBytes` | `16384` | Reserve subtracted from the transport limit |
| `ClaimCheck:MaxBytes` | `104857600` | Largest claim-checked payload a consumer downloads |

## Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.envelope.rejected` | Counter | `reason`, `transport` |
| `sinew.payload.size` | Histogram (bytes) | `route`, `codec` |
| `sinew.claim_check.uploads` | Counter | `route` |
| `sinew.claim_check.download.duration` | Histogram (s) | `store` |
| `sinew.duplicates` | Counter | `layer`, `result` (`duplicate`, `id_conflict`) |

## Testing

- **Binding conformance:** for every transport, round-trip every envelope field and extension, and assert that a reference CloudEvents SDK in another language reads the same attributes.
- **Byte identity:** the payload received equals the payload staged, byte for byte, on every adapter (including Dapr and SNS raw delivery).
- **Hostile ingress** (conformance kit): oversized, deep, unknown type, missing attributes, forged tenant, wrong content type, tampered claim check.
- **Compact envelope:** fuzz the parser with random bytes; unknown tags skipped; truncated input rejected without exceptions escaping as crashes.
- **Cross-target:** a .NET 10 producer and a .NET 11 consumer exchange every contract.

## Open questions

- Whether payload compression belongs in the envelope (a `contentencoding` extension) or stays a broker feature (Kafka batch compression).
- Whether `originsub` should be hashed by default.
- Whether to support the CloudEvents structured mode on Kafka for consumers that cannot read headers.

## Related

- [Headers and metadata](/guide/messaging/headers-and-metadata)
- [Claim check](/guide/durability/claim-check)
- [Encryption](/guide/security/encryption)
- [Messages](/guide/messages)
- [Transport SPI](/design/transport-spi)
- [Consumer host](/design/consumer-host)
