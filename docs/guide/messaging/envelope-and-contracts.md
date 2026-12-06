# Envelope and contracts

Every durable message travels in an envelope: a small set of attributes next to the payload. The envelope follows CloudEvents 1.0 and adds a few Sinew attributes. Receivers accept only message types you registered, so a payload is never parsed as a type you did not expect.

Design background is in [envelope and codecs](/design/envelope-and-codecs). This page describes what the `Sinew.Messaging` package does today.

## Register contracts

A contract ties a wire name and version to a CLR type, a codec and a destination. `ContractRegistryBuilder` is the only way to make a type sendable or receivable. Registering the same name and version twice, or the same CLR type twice, throws.

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#register-contracts{csharp}

- The codec is System.Text.Json with a source-generated `JsonTypeInfo<T>`, so nothing is discovered by reflection. A custom `IContractCodec<T>` can replace it for one contract.
- `orderingKey` selects the ordering key from the message. `StageOptions.OrderingKey` overrides it for one send.
- A receiver resolves a contract by name and version. A version of zero means "the only registered version" and is refused when several exist.

## Envelope attributes

| Attribute | Meaning |
|---|---|
| `id` | UUIDv7 created by the serializer from the `TimeProvider`. Unchanged when the relay resends. `StageOptions.MessageId` supplies one when a caller must know it before staging. |
| `source` | `/services/{ServiceName}` from `MessageSerializerOptions.ServiceName`. |
| `type`, `dataschema` | The wire name, and `urn:sinew:contract:{name}:{version}`. |
| `time` | Creation time, truncated to milliseconds. |
| `datacontenttype` | The contract's media type (`application/json`). |
| `subject` | The resolved topic, when set. |
| `correlationid` | The business flow. Defaults to the message's own ID, so a new flow starts at its first message. |
| `causationid` | The message that caused this one. A consumer sets it to the handled message. |
| `tenant`, `originsub`, `orderingkey` | Tenant, originating user subject and ordering key. |
| `expiresat` | Absolute expiry. `StageOptions.ExpiresIn` counts from the delivery time, so a message scheduled for next week does not expire on arrival. |
| `sinewenvversion` | The envelope format version. Currently `1`. |

The format version is independent of the package version. A reader refuses a version it does not know and ignores extension attributes it does not know. The stored form is a UTF-8 JSON object (`EnvelopeFormat`). On a broker the same attributes travel as `ce_*` headers with `content-type` and plain propagated headers (`CloudEventsHeaders`). `traceparent`, `tracestate` and `baggage` are reserved and cannot be used as propagated header names.

The payload is encoded once, when the message is staged, and the relay sends those exact bytes. Its XxHash128 hash is stored next to it and is what the inbox compares to detect an ID reused with a different payload.

## What a receiver checks

`MessageSerializer.Deserialize` runs these checks in order and returns the first failure as a reason code. Expected failures are values, never exceptions.

| Order | Check | Reason |
|---|---|---|
| 1 | Envelope parses (required attributes, format version) | `InvalidEnvelope` |
| 2 | Payload size at most `MaxPayloadBytes` (1 MiB by default) | `Oversize` |
| 3 | Contract is registered | `UnknownContract` |
| 4 | Content type matches the contract | `UnsupportedContentType` |
| 5 | Not past `expiresat` | `Expired` |
| 6 | Payload decodes | `DecodeFailed` |

The consumer adds `NoHandler`, `IdConflict` and `RetriesExhausted` (see [consumer and inbox](/guide/messaging/consumer-and-inbox)). All codes are constants on `RejectReason`.

## Not built yet

- A compact binary envelope and the claim-check header.
- Upcasting between contract versions. Two versions of one name can be registered, but the receiver hands the handler the type of the version it received.
- Encryption and signing of payloads.
