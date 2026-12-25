---
title: Headers and metadata
description: The per-message metadata you can set when you stage a message, the propagated headers, their limits, and what a handler can read.
type: reference
area: messaging
verified: 5457b84
---

# Headers and metadata

::: info Status
Built and tested in memory. Tested on .NET 10 and .NET 11 (envelope, staging options, header limits). Not built: `IMessageContext`, `PublishOptions`, header propagation allowlists and per-message header configuration on `PublishAsync`. Verified against: `StageOptions`, `EnvelopeHeader`, `CloudEventsHeaders`, `EnvelopeLimits` and the unit tests. Decision record: [ADR M8](/adr/M8-string-identity-and-wire-profiles).
:::

The attribute list and the receiver checks are on [envelope and contracts](/guide/messaging/envelope-and-contracts). This page lists the knobs that set metadata and the places you can read it.

## Set metadata when staging: `StageOptions`

Used with `MessageStager.StageAsync`, `ConsumeContext.StageAsync` and `IDirectPublisher.PublishAsync`. `IMessageScheduler` takes a time or a delay instead. `PublishAsync(evt, ct)` on `IDispatcher` takes no options: it copies the caller's tenant and leaves the rest to defaults.

| Property | Type | Default | Effect |
|---|---|---|---|
| `MessageId` | `string?` | new UUIDv7 | Own message ID, 1 to 128 characters, no control characters. A longer value is refused, not truncated. |
| `CorrelationId` | `string?` | the message's own ID | The business flow. |
| `CausationId` | `string?` | none | The message that caused this one. |
| `BusinessKey` | `BusinessKey?` | from `[BusinessKey]`, else inherited | Name and value people search by. |
| `ClaimCheck` | `string?` | none | Pointer to a body your own code stored. Carried, never resolved. Not used by the [claim check](/guide/durability/claim-check) |
| `Tenant` | `string?` | caller's tenant | Tenant, 1 to 128 characters, no control characters, like an ID. The receiver rejects a longer or malformed tenant as `InvalidEnvelope`. |
| `OriginSubject` | `string?` | none | Originating user, for audit only. |
| `OrderingKey` | `string?` | the contract's key function | Overrides the key for one message. No control characters. |
| `Subject` | `string?` | none | Resolved topic, no control characters. Topics are not built; see [topics](/guide/messaging/topics-and-broadcast). |
| `ExpiresIn` | `TimeSpan?` | none | Validity counted from `DeliverAt`. |
| `DeliverAt` | `DateTimeOffset?` | now | Delays the message until then. |
| `Headers` | `IReadOnlyDictionary<string,string>?` | none | Propagated headers. |

## Correlation and causation

A message staged by a consumer's handler through `ConsumeContext.StageAsync` gets the handled message as its causation, and the correlation, tenant and business key carry over unless the options set them. `PublishAsync` from a handler does not set correlation or causation.

## Propagated headers

Any header on the broker message that is not a `ce_` attribute, not `content-type`, and not reserved is read into `EnvelopeHeader.Headers`. Names `traceparent`, `tracestate` and `baggage` are reserved for trace context, see [telemetry](/guide/messaging/telemetry). On the wire the envelope attributes travel as `ce_*` headers. With the default CloudEvents wire profile, staging a message whose `Headers` contain a name starting with `ce_` or equal to `content-type` (in any case) throws `InvalidOperationException`: such a header would replace an envelope attribute on the wire.

## Limits

| Limit | Default | Counts |
|---|---|---|
| `EnvelopeLimits.MaxHeaderCount` | 256 | All headers of the message |
| `EnvelopeLimits.MaxHeaderNameLength` | 256 | Characters in one name |
| `EnvelopeLimits.MaxHeaderValueLength` | 8192 | Characters in one value |
| `EnvelopeFormat.MaxIdLength` | 128 | Message, correlation, causation ID, business key and tenant |

All must be 1 or more. A receiver rejects an over-limit message as `InvalidEnvelope`; there is no separate metric. To change the limits, pass `CloudEventsWireProfile.Create(new EnvelopeLimits { ... })` to `UseWireProfile`.

## What a handler can read

An `IEventHandler<T>` receives only the message. The envelope is not available to it through dependency injection. Code that needs the envelope, the delivery count or an idempotency key uses `ConsumeContext` (`Header`, `DeliveryCount`, `BusinessKey`, `IdempotencyKey`) through a [consumer](/guide/messaging/consumer-and-inbox) it wires itself. The log scope of a handled message carries identifiers; see [telemetry](/guide/messaging/telemetry).

## Security considerations

Headers and the business key are stored in the outbox and appear in logs and broker tools. Do not put secrets or personal data in them. `OriginSubject` never decides access.

## Related

- [Envelope and contracts](/guide/messaging/envelope-and-contracts)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [Envelope design](/design/envelope-and-codecs)
