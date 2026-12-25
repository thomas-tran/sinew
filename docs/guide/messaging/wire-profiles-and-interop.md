---
title: Wire profiles and interop
description: Wire profiles decide how a message looks on the broker, for interop with other systems.
type: concept
area: messaging
verified: 5457b84
---

# Wire profiles and interop

A wire profile decides how a message looks on the broker: which headers or properties carry the message ID and type, whether the body is CloudEvents, and what the broker's own subject and correlation fields hold. CloudEvents is the default. Use another profile on a route when the other side of the broker is a system you cannot change: a partner that sends plain application properties, or a subscription filter that reads a property by name.

::: info Status
Built and tested in memory: string message, correlation and causation IDs, the business key, the wire profile abstraction with a per-route setting, the `Sinew.Interop` plain-properties profile, and the consumer setting for an ID that arrives with a changed payload. The Service Bus transport carries the native message ID, subject and correlation ID; it was tested against a fake client and the emulator. Not built: a profile for any other format. The acceptance tests use invented messages, not recordings from a real system; see [limits](#limits). Decisions: [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

## String IDs and the business key

The message ID, correlation ID and causation ID are text. A message gets a UUIDv7 in its canonical text form unless you give one. An ID is 1 to 128 characters with no control characters. A longer one is refused when you stage the message, with the limit in the message; it is never cut short, because two long IDs that differ only at the end would collide.

<<< @/../samples/DocSamples/Interop.cs#stage-with-string-ids{csharp}

The same ID goes through the outbox row, the relay, the transport and the inbox, so a business-derived ID gives you broker duplicate detection and a stable inbox key. The outbox refuses a second row with the same ID in one tenant, in every store.

A business key is a name and a value that people search by, such as an order number. Mark one property of a message type, or set it per message:

<<< @/../samples/DocSamples/Interop.cs#outbound-contract{csharp}

<<< @/../samples/DocSamples/Interop.cs#business-key-option{csharp}

The order of precedence is the `StageOptions` value, then the marked property, then the key of the message being handled. A message staged from a handler carries the handled message's key unless it sets its own. The handler reads it from `ConsumeContext.BusinessKey`, and the receive span carries it as `sinew.business_key.name` and `sinew.business_key.value`.

<<< @/../samples/DocSamples/Interop.cs#handler-business-key{csharp}

The property is read by reflection once per staged message (`PropertyInfo.GetValue`), after being found once at registration. The attribute is the only place in the message path that uses reflection.

## Choose a profile for a route

Register the contracts, then give a destination its profile. A route without one uses the default, which is CloudEvents unless you set another with `UseWireProfile(profile)`.

<<< @/../samples/DocSamples/Interop.cs#configure-partner-route{csharp}

<<< @/../samples/DocSamples/Interop.cs#default-profile{csharp}

The same profile is used in three places for a destination: the stager checks that a message can be written, the relay writes it, and the consumer of a subscription on that destination reads it. A profile for a destination that no contract uses makes `AddSinewMessaging` throw, so a misspelled name is found before the first message.

The outbox keeps the envelope in Sinew's own format whatever the profile. Changing a route's profile changes how rows are sent from then on, including rows already staged.

The consumer checks the header that a profile returns. A message ID, type, source, tenant or other value that is too long or has control characters is refused as `InvalidEnvelope`, whatever the profile let through.

## The plain-properties profile

`PlainPropertiesProfile` is in the `Sinew.Interop` package. Every envelope value is one application property whose name you choose.

| Value | Default property | Notes |
|---|---|---|
| Message ID | `MessageId` | On read, the broker's native message ID is used when the property is missing |
| Message type | `MessageType` | The contract's wire name. Also written as the native subject when `WriteNativeProperties` is on |
| Contract version | `ContractVersion` | `null` turns it off. A received message without one is matched by name, which works while the name has one registered version |
| Correlation ID, causation ID | `CorrelationId`, `CausationId` | Correlation falls back to the native correlation ID on read |
| Time | `Timestamp` | UTC, millisecond precision. Without one on a received message, the broker's enqueue time, then the clock |
| Producer | `Producer` | `ProducerName` from configuration, else the envelope source (`/services/{ServiceName}`) |
| Tenant | none | Off by default. A message staged with a tenant is refused at staging when no property is set, instead of losing the tenant |
| Claim check pointer | `ClaimCheck` | Carried, never resolved |
| Business key | the key's own name | Written under the key name. Read from the names listed in `BusinessKeyProperties` |

Other properties on a received message become propagated headers, except the trace context headers. The broker's native content type is used when present, `application/json` otherwise. A received message with more headers, or a longer name or value, than `PlainPropertiesOptions.Limits` allows (the CloudEvents defaults: 256 headers, 256 characters per name, 8192 per value) is rejected as an invalid envelope.

### Resolving the message type

The type is read from `TypeSources` in order: the type property, then the broker subject. The first source with a value sets the type. If a later source has a different value, the message is rejected as an invalid envelope and the error names both sources. A message that names no type is rejected the same way. Nothing is guessed.

<<< @/../samples/DocSamples/Interop.cs#type-sources{csharp}

The contract allowlist still applies after that. A type that no registered contract names is rejected as `UnknownContract`.

### Contracts owned by another system

A name this service sends must be lower case: letters and digits separated by `.`, `-` or `_`. A name that only arrives from another system keeps its own spelling when registered with `inboundOnly: true`, and cannot be staged.

<<< @/../samples/DocSamples/Interop.cs#inbound-contract{csharp}

### Empty bodies and the claim check pointer

Some systems cannot send or accept a zero-byte body. With `EmptyBodyAsObject`, the profile writes `{}` for a message with no payload and reads `{}` as no payload.

<<< @/../samples/DocSamples/Interop.cs#empty-body{csharp}

The option is off by default because it changes how a real `{}` payload reads: a contract whose payload is exactly `{}` arrives as empty. The default JSON codec cannot decode an empty payload, so use the option with a codec that can, as the acceptance tests do.

A claim check pointer travels as a plain property. It belongs to your code: Sinew never follows it. The [claim check](/guide/durability/claim-check) that Sinew runs itself uses a header the other system does not know, so exclude an interop destination from it. The profile refuses, at staging, a message that has both a pointer and a body.

<<< @/../samples/DocSamples/Interop.cs#claim-check-pointer{csharp}

## An ID that arrives again with a changed payload

By default, an ID seen before with a different payload is rejected as `IdConflict`. A producer that sends an updated message under one business-derived ID needs the opposite. Choose it per subscription:

<<< @/../samples/DocSamples/Interop.cs#accept-changed-payload{csharp}

The handler runs again, and the new payload's hash replaces the stored one in the handler's transaction. A redelivery of the new payload is a duplicate. A redelivery of the old payload is accepted as another change, so an update that arrives out of order flips the state back; the handler has to cope with that, for example by comparing a version in the payload. This setting gives up the protection against a producer that reuses an ID by mistake.

## Failure behaviour

| Situation | Result |
|---|---|
| ID or tenant empty, longer than 128 characters or with a control character; ordering key or subject with a control character | At staging: `ArgumentException` naming the limit. On receive: the message is rejected as `InvalidEnvelope` |
| The profile cannot write the message (body and pointer, encrypted contract, tenant without a property) | At staging: `InvalidOperationException` with the profile, destination and reason. Nothing is staged |
| The profile cannot read the message | Rejected as `InvalidEnvelope`; the handler does not run |
| Two type sources disagree | Rejected as `InvalidEnvelope` |
| Unknown type | Rejected as `UnknownContract` |
| Encrypted contract on a plain-properties route | Refused at staging. Use CloudEvents for that route |

## Limits

- The acceptance tests in `tests/Sinew.Interop.Tests` use invented messages shaped like the adoption brief describes. None was recorded from a real system, so a pass does not show that a real partner's messages read or write correctly.
- A broker-side subscription filter is not tested. The in-memory transport has no filters, and the filter test evaluates the same predicate over the properties the profile wrote.
- The Azure Storage Queues transport carries headers and payload only. It ignores the native subject, correlation ID and message ID that a profile sets, so with that transport a plain-properties profile relies on the properties alone. A plain-properties profile that depends on the subject as a type source needs a transport that reports it, such as Service Bus.
- The plain-properties profile cannot carry an encrypted payload: there is no place for the key ID. Use CloudEvents for those routes.
- The plain-properties profile writes no expiry and no ordering key, so a message that crosses it has neither on the receiving side.
- `Sinew.Interop` makes no Native AOT or trimming claim: its project does not set `IsAotCompatible`, and no AOT sample publishes it.
- The string-ID schema and the changed-payload setting were run against PostgreSQL 17 in a container and SQL Server 2022 on LocalDB (also with read-committed snapshot on), on .NET 10 and .NET 11. No other SQL Server edition, Azure SQL or a managed PostgreSQL was tried.

## Related

- [Envelope and contracts](/guide/messaging/envelope-and-contracts)
- [Consumer and inbox](/guide/messaging/consumer-and-inbox)
- [Headers and metadata](/guide/messaging/headers-and-metadata)
- [Interop acceptance suite](/guide/messaging/interop-acceptance): the end-to-end tests, and how to add recordings from your system
- [ADR M8](/adr/M8-string-identity-and-wire-profiles)
