---
title: Direct publish without an outbox
description: Publish a message straight to the broker without an outbox, and what that gives up.
type: guide
area: messaging
verified: 5457b84
---

# Direct publish without an outbox

`PublishAsync` normally writes an integration event to the outbox, in the same transaction as your business write, and a relay sends it later. A service with no database transaction to join, such as a function that reacts to a request and tells another system, gains nothing from that. A direct publish encodes the message, applies the wire profile of its route, sends it through the transport, and returns when the broker has accepted it.

::: info Status
Built and tested in memory, on `net10.0` and `net11.0`. No direct publish was run against a real broker. Decisions: [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry), Accepted.
:::

## There is no atomicity with a database write

A direct publish is not part of any transaction. Take a service that saves an order and then publishes `OrderPlaced`:

| Order of the two steps | What a crash between them does |
|---|---|
| Save, then publish | The order exists and nobody is told. |
| Publish, then save | Other systems act on an order that was never saved. |

The outbox exists to remove that window. If a message must follow a database change, use `PublishAsync` with the outbox ([publishing integration events](/guide/messaging/publishing-integration-events)). Use a direct publish for a message that has no database write behind it, or one that can be lost or repeated without harm.

## Publish one message

Resolve `IDirectPublisher` and call it. It needs the contract registered with `AddContract`, as any message does, but it needs no store.

<<< @/../samples/DocSamples/DirectPublish.cs#direct-call{csharp}

`PublishAsync` returns the message ID after the broker accepted the message. The tenant of the current caller is copied into the envelope unless `StageOptions.Tenant` sets one, as with the outbox.

## Send a whole route directly

To make `PublishAsync` itself skip the outbox for one destination, mark the destination when you register messaging. Events of every other destination still use the outbox.

<<< @/../samples/DocSamples/DirectPublish.cs#direct-route{csharp}

A destination that no contract uses makes `AddSinewMessaging` throw, so a misspelled name is found before the first message.

## What happens when the send fails

The failure is thrown to the caller, from the transport as it came. Nothing is kept: no row, no retry and no backoff. Handle it where you handle other failed calls.

An exception does not say whether the broker accepted the message. A timeout can follow an accept. If you retry, give every attempt the same `StageOptions.MessageId`, and rely on the receiver to deduplicate by it (a Sinew consumer with the inbox does).

<<< @/../samples/DocSamples/DirectPublish.cs#direct-retry{csharp}

| Situation | Result |
|---|---|
| The transport throws | The same exception reaches the caller. Counted as `sinew.direct.publish` with `sinew.outcome` = `failed`. |
| The call is cancelled | `OperationCanceledException`. Not counted: whether the broker saw the message is unknown. |
| The route's wire profile cannot write the message | `InvalidOperationException` that names the profile, the destination and the reason. Nothing is sent. |
| The message has `StageOptions.DeliverAt` in the future | `InvalidOperationException`. Nothing holds the message until then. Use [scheduling](/guide/messaging/scheduling), which stages it in the outbox. |
| The type has no contract, or is registered inbound-only | `InvalidOperationException`, as for the outbox. |

## Wire profiles, encryption and tracing

The route's [wire profile](/guide/messaging/wire-profiles-and-interop) shapes the message exactly as it does for the relay, and the same profile check that stops a bad message at staging stops it here. Encryption works on a route whose profile can carry it, because it happens when the message is encoded (the plain-properties profile cannot). The send is a `publish {destination}` span that carries the trace context, and the log scope carries the message and correlation IDs ([messaging telemetry](/guide/messaging/telemetry)).

## Limits

- Delivery is at most once per call unless you retry, and at least once if you do. There is no outbox row to resend from after a crash.
- Two direct publishes with one ordering key keep their order only if the caller sends them one after the other. The outbox gives per-key order across processes; this path does not.
- Each call sends a batch of one. There is no batching across calls.
- A direct publish from inside a consumer handler is not part of the handler's transaction. If the handler fails and the broker redelivers the message, the direct publish runs again. Use `ConsumeContext.StageAsync` there.
- Not verified: this path against a real Azure Service Bus or Azure Storage Queues service.
- Native AOT and trimming were not run for this path. It adds no reflection beyond the serializer's.

## Related

- [Publishing integration events](/guide/messaging/publishing-integration-events)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [Messaging telemetry](/guide/messaging/telemetry)
- [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry)
