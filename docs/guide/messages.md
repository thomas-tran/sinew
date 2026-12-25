---
title: Messages
description: "The message kinds in Sinew, how to choose between them, and how to name, version and register messages that cross a process boundary."
type: concept
area: dispatch
verified: 5457b84
---

# Messages

::: info Status
Built. Tested on .NET 10 and .NET 11: the five message kinds, `[Message]`, `[BusinessKey]`, contract registration with System.Text.Json source generation, and rejection of unknown contracts. Not built: remote commands through `SendAsync`, upcasters (`IUpcaster`), the schema gate (SNW0104), the `[OrderingKey]` and `[Delivery]` attributes, and codec packages for Protobuf, MessagePack and Avro. Decision records: [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR M1](/adr/M1-dispatcher-to-outbox).
:::

A message is a C# record that describes a request (do this, tell me that) or a fact (this happened). Every use case starts with one. This page explains the message kinds, how to choose between them, and what you must do for a message that leaves the process.

## Definition

A **message** is an immutable record that implements one of the message interfaces (all derive from `IMessage`). A **contract** is the registration that ties a message type to a wire name, a version, a codec and a destination. See the [glossary](/reference/glossary).

## Context

Inside one process, a message is routed by its CLR type and nothing needs naming. When a message goes through a transport, the CLR type name must not be the identity, or you could not rename or move the record. `[Message]` gives the message a stable wire name and version. The receiver finds its type from that name and version, never from a type name in the payload.

## Concepts

### The five kinds

| Kind | Interface | Result | Handlers | Crosses the process? |
|---|---|---|---|---|
| Command | `ICommand` or `ICommand<TResult>` | None, or one value | Exactly one | No |
| Query | `IQuery<TResult>` | One value | Exactly one | No |
| Event | `IEvent` | None | Zero or more | No |
| Integration event | `IIntegrationEvent` | None | Zero or more, in any service | Yes, through the outbox |
| Stream query | `IStreamQuery<TItem>` | A sequence of items | Exactly one | No |

<<< @/../samples/DocSamples/MessagesPage.cs#kinds{csharp}

A second handler for a command, query or stream query is build error SNW0002, and none is SNW0001. Events may have no handler. See [handlers](/guide/handlers/) and [local events](/guide/handlers/events).

### Choosing

| You want to | Use | Example |
|---|---|---|
| Read data | `IQuery<T>` | `GetProduct` |
| Change state here | `ICommand` or `ICommand<T>` | `PlaceOrder` |
| Let other parts of this service react | `IEvent` | `CartAbandoned` |
| Tell other services something happened | `IIntegrationEvent` with `[Message]` | `OrderPlaced` |
| Return items over time | `IStreamQuery<T>` | `WatchStock` |

Two common mistakes:

- **Integration events for request and reply.** Publishing `GetStockLevel` and waiting for `StockLevelReturned` is a slow RPC. Call the other service, or keep a local read model fed by its events.
- **Commands for facts.** `NotifyShippingThatOrderWasConfirmed` couples Orders to Shipping. Publish `OrderConfirmed` and let Shipping decide.

### Integration events and `[Message]`

An integration event implements `IIntegrationEvent` and carries `[Message(name, Version = n)]`. `PublishAsync` writes it to the outbox in your transaction. A relay sends it, and consumers handle it at least once with inbox deduplication. See [publishing integration events](/guide/messaging/publishing-integration-events).

<<< @/../samples/DocSamples/MessagesPage.cs#integration-event{csharp}

Remote commands, meaning a command with a wire name and no local handler that `SendAsync` would stage, are not built. To ask another service to act, publish an event it handles.

### Wire names

`AddContract` reads the name and version from `[Message]`. The registry enforces these rules at startup:

| Rule | Effect when broken |
|---|---|
| A name this service sends is lower case letters and digits separated by `.`, `-` or `_` (`orders.order-placed`) | `InvalidOperationException`: "Wire name '...' is not allowed for a contract this service sends" |
| A wire name and version identify one contract | `InvalidOperationException`: "Contract '...' is already registered" |
| A CLR type has one contract | `InvalidOperationException`: "... is already registered under another wire name" |
| The version is at least 1 | `ArgumentOutOfRangeException` |
| The type has `[Message]` | `InvalidOperationException`: "... has no [Message] attribute" |

Conventions the code does not enforce: the first segment names the owning context, events are past tense, commands are imperative, a name is never reused for a different meaning, and the version is never part of the name (`orders.order-placed-v2` is a different message to every subscriber).

A contract that only arrives from another system may keep its own spelling when registered with `inboundOnly: true`. See [wire profiles and interop](/guide/messaging/wire-profiles-and-interop).

### Business key

`[BusinessKey]` marks one property as the business key. It is carried in the envelope and shown in logs and the quarantine listing, so you can find the messages of one order. `StageOptions.BusinessKey` overrides it for one send. See [headers and metadata](/guide/messaging/headers-and-metadata).

<<< @/../samples/DocSamples/MessagesPage.cs#wire-name-and-business-key{csharp}

### Versioning

`Version` starts at 1. Keep it for compatible changes and move to a new version only for a breaking one. The version is part of the contract key, so version 1 and version 2 of a name are separate registrations and separate CLR types.

| Compatible change (same version) | Breaking change (new version) |
|---|---|
| Add an optional property | Remove or add a required property |
| Rename or move the record | Change a property's type |
| Rename a property but keep its wire name with `[JsonPropertyName]` | Change a property's wire name |
| Reorder properties | Add an enum member that old readers reject |

Sinew does not check any of this at build time and has no upcasters: you write both versions and handle both. A receiver that does not know a name and version rejects the message before decoding, with reason `UnknownContract`. Roll out a new version in this order: deploy every consumer that reads it, then the producer that emits it, and remove the old version only after the longest retention of replayable and quarantined messages has passed.

<<< @/../samples/DocSamples/MessagesPage.cs#new-version{csharp}

<<< @/../tests/DocSamples.Tests/MessagesPageTests.cs#test-contract-versions{csharp}

## How it works

1. At startup `AddContract<T>(typeInfo, destination, ...)` reads `[Message]` and registers the contract. The codec is System.Text.Json over the `JsonTypeInfo<T>` from your own `JsonSerializerContext`, so nothing uses reflection.
2. At staging, the serializer encodes the payload once and writes the envelope (id, source, type, dataschema, time and the Sinew attributes). The stored bytes are not re-serialized when the relay resends.
3. At receipt, the envelope is checked, the contract is resolved by name and version, and the payload size is checked before decoding. Only then is the payload decoded.

The envelope attributes and rules are on [envelope and contracts](/guide/messaging/envelope-and-contracts).

## Using it

Declare the record with `[Message]`, add a `JsonSerializable` entry to your context, and call `AddContract` when you register messaging. The complete registration is in [publishing integration events](/guide/messaging/publishing-integration-events). Design records as `sealed record` types with positional or `init` properties, carry identifiers rather than entities, and never put card numbers or secrets in a message: use a payment token.

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `MessageSerializerOptions.MaxPayloadBytes` | 1048576 (1 MiB) | positive int | A larger payload is rejected as `Oversize` before decoding. `AddSinewMessaging` does not expose it: the registered serializer always uses the default. It changes only when you build a `MessageSerializer` yourself |
| `SinewMessagingBuilder.ServiceName` | entry assembly name | any string | Used as `/services/{ServiceName}` in the envelope `source` |
| `AddContract(... encrypt: true)` | `false` | bool | Encrypts the payload; needs a key provider. `[Encrypted]` on the type does the same for every registration, and `false` does not switch it off. See [encryption](/guide/security/encryption) |
| `AddContract(... inboundOnly: true)` | `false` | bool | The service only receives this contract; the name may use another system's spelling |

## Behaviour under failure

| Situation | What the framework does | What you see |
|---|---|---|
| Unknown name or version at the consumer | Rejects before decoding | Reason `UnknownContract` |
| Payload over `MaxPayloadBytes` | Rejects before decoding | Reason `Oversize` |
| Payload does not decode | Rejects | Reason `DecodeFailed` |
| Envelope is malformed | Rejects | Reason `InvalidEnvelope` |
| Same message ID with different bytes | Rejects | Reason `IdConflict` |
| Message expired before handling | Rejects | Reason `Expired` |
| Content type not supported | Rejects | Reason `UnsupportedContentType` |
| No handler subscribed for the contract | Rejects | Reason `NoHandler` |
| Encrypted contract arrives in plaintext, unknown key, failed authentication | Rejects | Reason `EncryptionRequired`, `UnknownKey` or `DecryptFailed` |
| Handler failed on every allowed attempt | Rejects | Reason `RetriesExhausted` |

The reasons are the constants of `RejectReason`. Rejected messages follow the consumer's failure policy and, when quarantine is on, are stored for replay: see [consumer lifecycle](/guide/messaging/consumer-lifecycle).

## Security considerations

- The CLR type name never appears on the wire, and the receiver only decodes types you registered. This closes attacks that rely on type names in payloads.
- Mark properties that hold personal data `[PersonalData]` and the message `[Encrypted]`. [SNW0601](/reference/analyzers#snw0601) warns when the second is missing. See [encryption](/guide/security/encryption).
- A message is data from a sender you may not control. Validate it as you would a request.

## Limits and non-goals

- Payload limit: 1 MiB (`SinewMessagingBuilder.MaxPayloadBytes`). Bodies above the limit of the transport need a [claim check](/guide/durability/claim-check). `StageOptions.ClaimCheck` is a different thing: a pointer to a body your own code stored, which Sinew carries and never resolves.
- Message and correlation IDs are strings of 1 to 128 characters.
- Not built: upcasters, build-time compatibility checks, codec packages other than JSON (a custom `IContractCodec<T>` can replace JSON for one contract), `[OrderingKey]` (use the `orderingKey` argument of `AddContract`), `[Delivery]`.

## Operations

Rejections are counted and logged by the consumer. Metric names are in [metrics](/reference/metrics) and [messaging telemetry](/guide/messaging/telemetry).

## Compare and choose

Use a plain `IEvent` when only this process cares. Use an integration event when another service, or a handler that must survive a restart, has to see it. Use a command when exactly one handler must act.

## Troubleshooting

| Error | Cause | Fix |
|---|---|---|
| `... has no [Message] attribute, so it has no wire name` | `AddContract` on a type without `[Message]` | Add `[Message("service.name", Version = 1)]` |
| `Wire name '...' is not allowed for a contract this service sends` | Upper case or other characters | Use lower case, or `inboundOnly: true` for a name another system owns |
| `Contract '...' is already registered` | Two types share a name and version | Give the second a new version |

## Related

- [Handlers](/guide/handlers/)
- [Envelope and contracts](/guide/messaging/envelope-and-contracts)
- [Publishing integration events](/guide/messaging/publishing-integration-events)
- [Envelope and codecs design](/design/envelope-and-codecs)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
