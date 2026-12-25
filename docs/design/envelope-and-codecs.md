---
title: Envelope and codecs design
description: Design of the envelope, its header mappings, payload hashing, the contract allowlist and message IDs.
type: design
area: messaging
verified: 5457b84
---

# Envelope and codecs design

::: info Status
Built and tested in memory: the CloudEvents envelope and its stored JSON form, `ce_*` header mapping, string message IDs, XxHash128 payload hashing, the contract allowlist, receiver checks, header limits, payload encryption (scheme version 2 binds the expiry) and the wire profile abstraction. The Service Bus and Storage Queues adapters carry the envelope as application properties and as a framed message. Not built: the compact binary envelope, codecs other than System.Text.Json, upcasting, signatures, the `originregion`, `cell` and `replyto` attributes, the `Envelope:*`, `Codecs:*` and `ClaimCheck:*` keys, the envelope metrics, and the header mappings for Kafka, SQS, SNS, Pub/Sub, MQTT, Dapr and database queues. Sections about those are design intent, were not verified against the code, and are marked. Nothing here ran against a real broker. Where this page and [envelope and contracts](/guide/messaging/envelope-and-contracts) differ, the guide and the code win. Decision records: [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR M6](/adr/M6-message-encryption).
:::

Every durable message travels as an envelope (CloudEvents 1.0 attributes plus Sinew extensions) and a payload (bytes produced once by a codec at staging and never re-serialized). This page defines the envelope fields, their mapping to transport headers, payload encryption and hashing, the contract allowlist and message IDs. It also keeps the design of the compact binary envelope and of claim check, which are not built. The user-facing view is in [headers and metadata](/guide/messaging/headers-and-metadata) and [envelope and contracts](/guide/messaging/envelope-and-contracts).

## Responsibilities

- Define the logical envelope and its versioning.
- Map the envelope to broker headers using the CloudEvents protocol bindings where they exist, so non-.NET services can read it.
- Provide a compact binary envelope for high-volume telemetry routes (not built).
- Encode payloads once; hash the stored bytes for ID-conflict detection.
- Resolve the wire type from an allowlist before any deserialization; enforce the payload size limit. Depth limits are not built.
- Decide claim check at staging from transport and store limits (replaced: the relay decides when it sends, [ADR M19](/adr/M19-claim-check)).

## Non-goals

- Schema registry management. Avro and Protobuf codecs integrate with a registry; they do not run one.
- Broker-specific features beyond mapping (sessions, filters, topology): those are adapter concerns in [transport SPI](/design/transport-spi).
- Encryption key management. A key provider supplies the keys ([encryption](/guide/security/encryption)); this page only fixes where the encryption fields travel.

## Context

The envelope is built by the message serializer when a message is staged, stored in the outbox row's `envelope` column as JSON ([message store schema](/design/message-store-schema)), mapped to headers by the route's wire profile when the [relay](/design/relay) sends it, and parsed and validated by the [consumer host](/design/consumer-host) before anything else happens.

## Data structures

### Envelope fields

| Field | CloudEvents | Example | Rules |
|---|---|---|---|
| `id` | Required | `0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d` | Text of 1 to 128 characters, no control characters. A UUIDv7 string by default, assigned at staging unless `StageOptions.MessageId` supplies one, never regenerated ([ADR M8](/adr/M8-string-identity-and-wire-profiles)) |
| `source` | Required | `/services/orders` | `/services/{ServiceName}`; `MessageSerializerOptions.ServiceName` defaults to the entry assembly name |
| `specversion` | Required | `1.0` | Always `1.0` |
| `type` | Required | `orders.order-placed` | The `[Message]` wire name. Never a CLR type name |
| `time` | Required by Sinew | `2026-12-05T10:15:30.123Z` | Staging time, UTC, millisecond precision |
| `dataschema` | Optional (always written) | `urn:sinew:contract:orders.order-placed:1` | Wire name and contract version; selects the reader |
| `datacontenttype` | Required by Sinew | `application/json` | The contract codec's media type. Only `application/json` is built; `application/x-protobuf`, `application/msgpack` and `avro/binary` are design |
| `subject` | Optional | `pricing.au.electronics` | Resolved topic, when the message has one |
| `correlationid` | Extension | Opaque text, 1 to 128 characters | Business flow; defaults to the message's own ID; copied from the handled message when a handler stages one |
| `causationid` | Extension | Opaque text, 1 to 128 characters | ID of the message that caused this one; set by a consumer's staging call |
| `businesskeyname`, `businesskey` | Extension | `order-id`; `A-1001` | Name and value people search by, from `[BusinessKey]` or `StageOptions.BusinessKey` |
| `tenant` | Extension | `seller-42` | From the caller context. The consumer host takes it as it arrives and does not check it against an allowed scope |
| `orderingkey` | Extension | `0192f3c1...` | Ordering key from the contract's key function or `StageOptions.OrderingKey` |
| `expiresat` | Extension | `2026-12-05T10:20:30.000Z` | Absolute expiry from `StageOptions.ExpiresIn`, counted from the delivery time. There is no `[Expires]` attribute. Bound into the encryption associated data from scheme version 2 |
| `originregion` | Extension | `australiaeast` | Not built. Producing region; replication loop guard |
| `cell` | Extension | `cell-3` | Not built. Producing cell |
| `replyto` | Extension | Reply address | Not built. Only on `RequestAsync` requests |
| `originsub` | Extension | `c-8a1f` | Originating user subject, for consumer audit only; set with `StageOptions.OriginSubject` and copied by a consumer when it stages. There is no `Envelope:PropagateOriginSubject` key |
| `claimcheck` | Extension | An opaque pointer | Carried and never resolved. The design adds the blob reference, the SHA-256 of the stored bytes and the length |
| `sinewencalg`, `sinewenckeyid`, `sinewencver` | Extension | `A256GCM`; `orders-2026-12`; `2` | Built (ADR [M6](/adr/M6-message-encryption)). Present together, only on encrypted messages: algorithm, key ID, scheme version (written as 2; 1 is still read). The wrapped-data-key attributes `encdek` and `enckek` of the earlier design are not built |
| `signature` | Extension | Detached JWS | Not built. Optional producer signature |
| `sinewenvversion` | Extension | `1`, or `2` when the payload is encrypted | Envelope format version ([versioning](/design/versioning-and-compatibility)). A reader that predates encryption refuses `2` |

Not in the envelope: the deadline (never propagated, [ADR-005](/design/#architecture-decision-records)), the attempt count (a property of the delivery, not the message), credentials of any kind.

Trace context (`traceparent`, `tracestate`) and W3C `baggage` travel in the transport's native headers, not as CloudEvents extensions. Propagated headers (`StageOptions.Headers`) travel as plain headers next to the envelope. An allowlist of propagated headers is not built.

**Invariants**
- Unknown extensions are ignored by readers, as CloudEvents requires. Adding an optional extension is never a breaking change.
- A reader rejects an envelope that lacks any required attribute (`InvalidEnvelope`).
- The envelope never contains a CLR type name, assembly name or anything a reader would use to load a type.

### Logical model

The envelope is the public record `EnvelopeHeader`. The listing shows its members; the XML docs in `src/Sinew.Messaging/Envelope/EnvelopeHeader.cs` are the reference.

```csharp
public sealed record EnvelopeHeader
{
    public required string Id { get; init; }
    public required string Source { get; init; }
    public required ContractKey Contract { get; init; }      // (wire name, version), from type + dataschema
    public required DateTimeOffset Time { get; init; }
    public required string ContentType { get; init; }
    public string? Subject { get; init; }
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public BusinessKey? BusinessKey { get; init; }
    public string? ClaimCheck { get; init; }
    public string? Tenant { get; init; }
    public string? OrderingKey { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string? OriginSubject { get; init; }
    public PayloadEncryption? Encryption { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; }   // propagated headers
}
```

The outbox `envelope` column stores the header as one UTF-8 JSON object that uses the CloudEvents attribute names (`EnvelopeFormat`), whatever wire profile a route uses later. The relay maps that header to broker headers with the route's wire profile.

## Algorithms

### Header mapping per transport

Built. The default wire profile, `CloudEventsWireProfile`, writes every attribute as a `ce_*` header (the CloudEvents Kafka binary-mode names), the media type as `content-type`, and propagated headers as plain headers (`CloudEventsHeaders`). `traceparent`, `tracestate` and `baggage` are reserved. On read, a message with more than 256 headers, a name over 256 characters or a value over 8,192 characters is refused as `InvalidEnvelope` (`EnvelopeLimits`). Unknown `ce_` attributes are ignored. Another profile can replace the mapping per destination ([wire profiles and interop](/guide/messaging/wire-profiles-and-interop)).

| Transport | What the adapter does |
|---|---|
| Azure Service Bus | The profile's headers become application properties under the same names (`ce_id`, `ce_type` and so on, not a `cloudEvents_` prefix). `MessageId`, `ContentType`, `Subject` and `CorrelationId` are also set natively. On an entity that requires sessions the ordering key is the `SessionId`. A delivery time in the future sets `ScheduledEnqueueTime`. `TimeToLive` is not set from `expiresat`: the consumer checks expiry, so an expired message reaches quarantine instead of being dropped by the broker. Property names that start with the transport's reserved prefix are refused |
| Azure Storage Queues | One frame per message: a format byte, the length of the header JSON, the headers as a JSON object of strings, then the payload bytes unchanged. The frame is at most 48 KiB, so its Base64 form fits the 64 KiB service limit |
| In memory | The headers and payload are held as sent |

::: warning Not built
The rest of this section is the design for transports that have no adapter. Do not rely on any name or number in it, and note that it assumes prefixes (`cloudEvents_`, `ce-`) that the built adapters do not use.
:::

| Transport | CloudEvents attributes and extensions | Native properties used | Notes |
|---|---|---|---|
| Kafka (and Event Hubs Kafka endpoint) | Kafka binding, binary mode: headers `ce_id`, `ce_source`, `ce_specversion`, `ce_type`, `ce_time`, `ce_dataschema`, `ce_subject`, `ce_tenant`, `ce_correlationid`, ... | `content-type` header; record key = `orderingkey` (UTF-8) | No header count limit; headers count toward the record size |
| Azure Service Bus | AMQP binding: application properties with the `cloudEvents_` prefix (readers also accept `cloudEvents:`) | `MessageId` = `id`; `SessionId` = `orderingkey` on session entities; `Subject` = `subject`; `ContentType`; `CorrelationId` = `correlationid`; `ScheduledEnqueueTime` for the final scheduling hop | Native `TimeToLive` is not set from `expiresat`: expiry is checked by the consumer so expired messages reach quarantine, not a silent broker drop |
| Azure Event Hubs (AMQP) | Application properties with the `cloudEvents_` prefix | Partition key = `orderingkey`; `MessageId`; `ContentType` | Compact envelope available (below) |
| RabbitMQ (built) | The envelope headers as the relay passes them, in the headers table, with no extra prefix. Names starting `sinew.` are reserved | `message-id`, `content-type`, `correlation-id`, `type` = subject; the queue name is the routing key; persistent | `expiration` is not set, for the same reason as Service Bus. `orderingkey` is not used: ordering is a single active consumer per queue. See [ADR M17](/adr/M17-rabbitmq-transport) |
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

### Not built: Compact binary envelope

::: warning Not built
There is no compact envelope, no `Envelope:CompactRoutes` key and no `sinew-env` header. The stored and sent envelope is the JSON and `ce_*` form above. The layout below is design intent.
:::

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

1. The codec encodes the message once. The default is System.Text.Json with a source-generated `JsonTypeInfo<T>`; a custom `IContractCodec<T>` can replace it for one contract. Codecs for other formats are not built.
2. For a contract whose type is marked `[Encrypted]`, or that is registered with `encrypt: true`, the encoded bytes are encrypted with AES-256-GCM under the key the key provider names as current, with a random 96-bit nonce. The payload becomes `nonce || ciphertext || tag`. The associated data binds the key ID, algorithm, scheme version, message ID, contract name and version, the tenant and, from scheme version 2, the expiry, each text field length-prefixed. A ciphertext therefore cannot be moved to another envelope, and its expiry cannot be changed or removed. The key ID, algorithm and scheme version travel in `sinewenckeyid`, `sinewencalg` and `sinewencver`. The full layout is in [security](/design/security#payload-encryption). A wrapped data key in every message (`encdek`, `enckek`) is not built.
3. An oversized body is replaced with a reference later, when the relay sends it ([ADR M19](/adr/M19-claim-check)).
4. The bytes are hashed, written to the outbox and never touched again. The relay sends exactly these bytes.

```csharp
public interface IContractCodec<T>
    where T : notnull
{
    string ContentType { get; }
    void Encode(T message, IBufferWriter<byte> output);
    T Decode(ReadOnlySequence<byte> payload);   // throws JsonException or InvalidDataException on bad bytes
}
```

### Payload hashing

| Hash | Over | Algorithm | Used for |
|---|---|---|---|
| Payload hash | The stored payload bytes (after encoding and encryption) | `XxHash128` (16 bytes), `PayloadHash.Compute` | Outbox and inbox `payload_hash`, `IdConflict` detection |
| Request hash | The serialized request of an idempotent HTTP route | SHA-256 | Idempotency receipts ([idempotency receipts](/guide/durability/idempotency-receipts)) |

The design adds a SHA-256 claim-check hash over blob bytes, because a blob crosses a separate trust boundary. It is built: the hash is the name of the blob and is checked on receive ([ADR M19](/adr/M19-claim-check)).

The payload hash is non-cryptographic on purpose. It detects a producer that reuses an ID with different content, which is a bug, not an attack: a producer able to forge a collision can already publish to the destination. It is 16 bytes per inbox row.

Invariant: a message ID never carries two different payloads. With the default inbox strategy the consumer compares the hash of the received bytes with the inbox row's hash for that ID; a mismatch quarantines the message as `IdConflict`. `InboxAcceptingChangedPayload` is the alternative strategy for consumers that accept a changed payload under one ID.

### Receiving: allowlist and limits

The receive-side steps run in this order, before the handler and before any type is instantiated. The first failure is returned as a reason code from `RejectReason`.

1. **Envelope.** Parse the headers; required attributes present and well-formed; header counts and lengths within `EnvelopeLimits`; envelope format version supported. Reason `InvalidEnvelope`.
2. **Size.** Reject a payload larger than `MessageSerializerOptions.MaxPayloadBytes` (1 MiB). Reason `Oversize`.
3. **Contract.** Look up (`type`, version from `dataschema`) in the registry's allowlist. A miss is `UnknownContract` and the payload is never parsed. A version of zero (no `dataschema`, from a foreign producer) resolves only when exactly one version of the name is registered.
4. **Content type.** The contract's codec must match `datacontenttype`. Reason `UnsupportedContentType`.
5. **Expiry.** `expiresat` at or before now: `Expired`.
6. **Decrypt.** A plaintext message for a contract that requires encryption is `EncryptionRequired`. An unknown key is `UnknownKey`. A failed authentication, including a changed expiry or tenant, is `DecryptFailed`.
7. **Decode.** A payload the codec cannot read is `DecodeFailed`.

The consumer adds its own reasons (`IdConflict`, `NoHandler`, `RetriesExhausted`) as described in [consumer host](/design/consumer-host). Every rejection is a quarantine with the reason code, never a silent drop.

::: warning Not built
A tenant check against an allowed scope, the `Codecs:MaxPayloadBytes`, `Codecs:MaxDepth` and `ClaimCheck:MaxBytes` keys, a decode depth limit and a size limit taken from the transport are design intent only.
:::

### Size limits and claim-check thresholds

::: warning The built claim check differs
[ADR M19](/adr/M19-claim-check) replaced this design: the payload is stored at send and not at staging, the blob is named after its SHA-256, the store limit plays no part, and there are no configuration keys. The built size limits are `MaxPayloadBytes` on receive and `MaxMessageBytes` of each transport. The broker and store limits below are design inputs and were not checked.
:::

The claim-check threshold is the transport's limit minus `ClaimCheck:HeaderReserveBytes` (16 KiB), so headers and encryption overhead fit. For stores with item size limits, the store limit also applies, because the outbox row must fit in one item.

| Transport | Broker limit | Default threshold |
|---|---|---|
| Kafka | About 1 MB by default (`message.max.bytes`); per-topic `max.message.bytes` | Topic's configured maximum − reserve |
| Azure Service Bus | 256 KB Standard; Premium 1 MB by default, configurable up to 100 MB | Entity's configured maximum − reserve |
| Azure Event Hubs | 1 MB | 1 MB − reserve |
| Amazon SQS | 1 MiB | 1 MiB − reserve |
| Amazon SNS | 256 KiB by default, configurable to 1 MiB | Topic's configured size − reserve |
| Google Pub/Sub | 10 MB | 10 MB − reserve |
| RabbitMQ (built) | `max_message_size`, 16 MiB by default in 4.x | The `MaxMessageBytes` option (16 MiB) − reserve |
| Dapr | Depends on the underlying component | Set per transport ([Dapr](/guide/transports/dapr)) |
| Database queues | Store-dependent | `16 MiB` (configurable) |

| Store | Item limit | Effect |
|---|---|---|
| Cosmos DB | 2 MB per item, 2 MB per transactional batch | Threshold = min(transport threshold, item limit − 64 KiB for document overhead); base64 encoding of the payload counts |
| DynamoDB | 400 KB per item; 4 MB per transaction | Threshold = min(transport threshold, 350 KB) |
| PostgreSQL, SQL Server | No practical limit | Transport threshold only |

Claim check is decided **at staging**: the body is uploaded before the outbox row is written, under `{tenant}/{yyyy}/{MM}/{dd}/{messageId}`. A rolled-back transaction leaves an orphan blob, which the storage lifecycle rule removes by age; the framework never deletes blobs after consumption, because several subscribers and later replays may read them. If the relay finds at send time that a message plus headers still exceeds the broker's limit (for example, a broker limit lowered after staging), the row is quarantined with reason `Oversize` and an alert fires.

### Message IDs

- A message ID is an opaque string of 1 to 128 characters ([ADR M8](/adr/M8-string-identity-and-wire-profiles)). Staging generates the canonical text of `Guid.CreateVersion7(timeProvider.GetUtcNow())` unless `StageOptions.MessageId` supplies one, so tests control the timestamp.
- A foreign ID from another producer is kept as the string it arrived as. There is no mapping to a name-based UUID.
- **Not an ordering primitive.** `Guid.CreateVersion7` does not guarantee monotonic values within one millisecond. Ordering comes from the outbox `sequence`, broker offsets or the ordering key, never from comparing IDs.
- Stores keep IDs as text with a binary collation, not as `uuid`, so `Order-1` and `order-1` are different IDs ([message store schema](/design/message-store-schema)).

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Producer reuses an ID with different content | Inbox hash mismatch | Quarantine `IdConflict` | An ID never carries two payloads |
| Unknown type or version | Allowlist miss | Quarantine `UnknownContract`; payload not parsed | No type is resolved from the wire |
| Oversized payload | Size check | Quarantine `Oversize` | Limit enforced before deserialization |
| Invalid JSON for the contract | The codec throws | Quarantine `DecodeFailed` | A bad payload never reaches the handler |
| Expiry or tenant changed on an encrypted message | Authentication fails | Quarantine `DecryptFailed` | The bound fields cannot be rewritten |
| Broker or proxy rewrites the body | Hash differs on redelivery | `IdConflict` on the duplicate | Bytes are compared, not parsed values |
| Readers older than a new envelope extension | Unknown extension | Ignored | Optional extensions are non-breaking |

## Performance considerations

These are design statements, not measurements.

- One serialization per message; the relay sends the stored bytes and never re-serializes.
- `XxHash128` hashing is small next to serialization.
- Allowlist lookup is a dictionary probe on a struct key.

## Configuration

| Option | Default | Meaning |
|---|---|---|
| `MessageSerializerOptions.ServiceName` (`SinewMessagingBuilder.ServiceName`) | Entry assembly name | Used in `source` (`/services/{ServiceName}`) |
| `MessageSerializerOptions.MaxPayloadBytes` | `1048576` | Receive-side payload size limit |
| `EnvelopeLimits.MaxHeaderCount` / `MaxHeaderNameLength` / `MaxHeaderValueLength` | `256` / `256` / `8192` | Header limits applied when a message is read; pass `CloudEventsWireProfile.Create(limits)` to change them |
| `MessageSerializerOptions.KeyProvider` | none | Key provider for encrypted contracts |

::: warning Not built
`Envelope:CompactRoutes`, `Envelope:WriteVersion`, `Envelope:PropagateOriginSubject`, `Codecs:MaxPayloadBytes`, `Codecs:MaxDepth`, `ClaimCheck:HeaderReserveBytes` and `ClaimCheck:MaxBytes` are design intent. No code reads them. The built options are properties, not configuration keys.
:::

## Observability

Built: `sinew.duplicates` (counter, tags `sinew.layer` and `sinew.consumer`) and `sinew.quarantine.added` (tag `sinew.reason`), which counts every refusal reason above. See the [metrics reference](/reference/metrics).

::: warning Not built
`sinew.envelope.rejected`, `sinew.payload.size`, `sinew.claim_check.uploads` and `sinew.claim_check.download.duration` are design intent and are not emitted. The claim check emits `sinew.claimcheck.payloads`.
:::

## Testing

The items below are the design targets. The built tests cover the envelope format, the `ce_*` mapping, header limits, the serializer checks and the encryption cases; the others were not verified.

- **Binding conformance:** for every transport, round-trip every envelope field and extension, and assert that a reference CloudEvents SDK in another language reads the same attributes.
- **Byte identity:** the payload received equals the payload staged, byte for byte, on every adapter (including Dapr and SNS raw delivery).
- **Hostile ingress** (conformance kit): oversized, deep, unknown type, missing attributes, forged tenant, wrong content type, tampered claim check.
- **Cross-target:** a .NET 10 producer and a .NET 11 consumer exchange every contract.

## Open questions

- Whether payload compression belongs in the envelope (a `contentencoding` extension) or stays a broker feature (Kafka batch compression).
- Whether `originsub` should be hashed by default, or left to the caller as today.
- Whether to support the CloudEvents structured mode on Kafka for consumers that cannot read headers.

## Related

- [Headers and metadata](/guide/messaging/headers-and-metadata)
- [Claim check](/guide/durability/claim-check)
- [Encryption](/guide/security/encryption)
- [Messages](/guide/messages)
- [Transport SPI](/design/transport-spi)
- [Consumer host](/design/consumer-host)
