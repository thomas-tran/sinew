---
title: Envelope and contracts
description: The CloudEvents-based envelope, contract registration and the checks a receiver runs.
type: concept
area: messaging
verified: 5457b84
---

# Envelope and contracts

::: info Status
Built and tested in memory. Tested on .NET 10 and .NET 11: contracts, the CloudEvents envelope, receiver checks. Not verified against a real broker. Not built: a binary envelope, upcasting, payload signing. Decision record: [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

Every durable message travels in an envelope: a small set of attributes next to the payload. The envelope follows CloudEvents 1.0 and adds a few Sinew attributes. Receivers accept only message types you registered, so a payload is never parsed as a type you did not expect.

Design background is in [envelope and codecs](/design/envelope-and-codecs). This page describes what the `Sinew.Messaging` package does today.

## Register contracts

A contract ties a wire name and version to a CLR type, a codec and a destination. A type is sendable or receivable only when it is registered: with `AddContract<T>` on the messaging builder, or with `ContractRegistryBuilder` when you wire the pieces yourself. Registering the same name and version twice, or the same CLR type twice, throws.

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#register-contracts{csharp}

- The codec is System.Text.Json with a source-generated `JsonTypeInfo<T>`, so nothing is discovered by reflection. A custom `IContractCodec<T>` can replace it for one contract.
- `orderingKey` selects the ordering key from the message. `StageOptions.OrderingKey` overrides it for one send.
- A receiver resolves a contract by name and version. A version of zero means "the only registered version" and is refused when several exist.
- A name this service sends must be lower case (letters and digits separated by `.`, `-` or `_`). A contract that only arrives from another system keeps its own spelling when registered with `inboundOnly: true`, and cannot be staged. See [wire profiles and interop](/guide/messaging/wire-profiles-and-interop).

## Envelope attributes

| Attribute | Meaning |
|---|---|
| `id` | Text of 1 to 128 characters. A UUIDv7 in its canonical form, created from the `TimeProvider`, unless `StageOptions.MessageId` supplies one (a business-derived ID, for example). Unchanged when the relay resends. A longer ID is refused at staging and never truncated. |
| `source` | `/services/{ServiceName}` from `MessageSerializerOptions.ServiceName`. |
| `type`, `dataschema` | The wire name, and `urn:sinew:contract:{name}:{version}`. |
| `time` | Creation time, truncated to milliseconds. |
| `datacontenttype` | The contract's media type (`application/json`). |
| `subject` | The resolved topic, when set. |
| `correlationid` | The business flow, as text (same rule as `id`). Defaults to the message's own ID, so a new flow starts at its first message. |
| `causationid` | The message that caused this one, as text. A consumer sets it to the handled message. |
| `businesskeyname`, `businesskey` | A name and value people search by, from `[BusinessKey]` on a property or `StageOptions.BusinessKey`. A message staged by a handler inherits the handled message's key. |
| `claimcheck` | A pointer to a payload your own code stored. Carried only. Sinew's own [claim check](/guide/durability/claim-check) uses the transport header `sinew-claimcheck` instead. |
| `tenant`, `originsub`, `orderingkey` | Tenant, originating user subject and ordering key. |
| `expiresat` | Absolute expiry. `StageOptions.ExpiresIn` counts from the delivery time, so a message scheduled for next week does not expire on arrival. |
| `sinewenvversion` | The envelope format version: `1`, or `2` for an encrypted message. |
| `sinewencalg`, `sinewenckeyid`, `sinewencver` | Present only on an encrypted message: the algorithm (`A256GCM`), the key ID and the encryption scheme version. See [encryption](/guide/security/encryption). |

The attributes above are the CloudEvents profile, the default. A route can use another [wire profile](/guide/messaging/wire-profiles-and-interop), which changes only how the envelope maps to the broker message.

The format version is independent of the package version. A reader refuses a version it does not know and ignores extension attributes it does not know. The stored form is a UTF-8 JSON object (`EnvelopeFormat`). On a broker the same attributes travel as `ce_*` headers with `content-type` and plain propagated headers (`CloudEventsHeaders`). `traceparent`, `tracestate` and `baggage` are reserved and cannot be used as propagated header names.

The payload is encoded once, when the message is staged, and the relay sends those exact bytes. Its XxHash128 hash is stored next to it and is what the inbox compares to detect an ID reused with a different payload.

## What a receiver checks

The wire profile parses the envelope, then `MessageSerializer.DeserializeAsync` runs the remaining checks in order and returns the first failure as a reason code. Expected failures are values, never exceptions.

| Order | Check | Reason |
|---|---|---|
| 1 | Envelope parses (required attributes, format version) | `InvalidEnvelope` |
| 2 | Payload size at most `MaxPayloadBytes` (1 MiB by default) | `Oversize` |
| 3 | Contract is registered | `UnknownContract` |
| 4 | Content type matches the contract | `UnsupportedContentType` |
| 5 | Not past `expiresat` | `Expired` |
| 6 | Encryption matches the contract, the key is known and the payload authenticates | `EncryptionRequired`, `UnknownKey`, `DecryptFailed` |
| 7 | Payload decodes | `DecodeFailed` |

The consumer adds `NoHandler`, `IdConflict` and `RetriesExhausted` (see [consumer and inbox](/guide/messaging/consumer-and-inbox)). All codes are constants on `RejectReason`.

## Not built yet

- A compact binary envelope.
- Upcasting between contract versions. Two versions of one name can be registered, but the receiver hands the handler the type of the version it received.
- Signing of payloads. Payload encryption is built; see [encryption](/guide/security/encryption).
