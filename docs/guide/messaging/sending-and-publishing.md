---
title: Sending and publishing
description: Which members of IDispatcher and which messaging interfaces send, publish and schedule messages today, and what each one does.
type: reference
area: messaging
verified: af13b92
---

# Sending and publishing

::: info Status
Built and tested on net10.0 and net11.0, in memory and on PostgreSQL. Not built: `PublishToTopicAsync`, `BroadcastToInstancesAsync`, `RequestAsync`, remote commands through `SendAsync`, `AsSystem`, `ForTenant`, `PublishOptions` and publishing with a configure callback. Verified against: `Dispatching.cs`, the messaging `PublicAPI.Shipped.txt` and the tests. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry).
:::

Several interfaces send messages. `IDispatcher` runs handlers in the process; messaging adds a publisher, a stager, a direct publisher and a scheduler. This page is a table of what each does.

## `IDispatcher`

| Member | What it does |
|---|---|
| `SendAsync` for a command or a query | Runs the one local handler in this process and returns its result. It never crosses a broker. |
| `TrySendAsync` | The same, and returns a `DispatchResult` instead of throwing a `DispatchFailedException`. |
| `StreamAsync` | Streams results from a stream query. |
| `PublishAsync<TEvent>(evt, ct)` for an `IEvent` | Runs the local event handlers (sequential or parallel, by `[PublishStrategy]`). |
| `PublishAsync<TEvent>(evt, ct)` for an `IIntegrationEvent` | Does not run local handlers. Stages the event in the outbox in the transaction that is current for the scope, or in a short transaction of its own. With `PublishDirect(destination)` for its destination, sends it to the transport instead. Throws `InvalidOperationException` when messaging is not configured, and denies a scope that has no caller. |

See [publishing integration events](/guide/messaging/publishing-integration-events) and the [handlers guide](/guide/handlers/events).

## Other ways to send

| Interface or type | Use it to | Atomic with your write |
|---|---|---|
| `MessageStager` | Stage a message with `StageOptions` in a store transaction you hold. See [outbox and relay](/guide/messaging/outbox-and-relay). | Yes |
| `ConsumeContext.StageAsync` | Stage a follow-up from a consumer, in the transaction that holds the inbox record. | Yes |
| `IDirectPublisher.PublishAsync` | Send straight to the broker and return when it accepts. See [direct publish](/guide/messaging/direct-publish). | No |
| `IMessageScheduler.ScheduleAsync` (time or delay) and `CancelScheduledAsync` | Send later, cancel before the relay claims it. See [scheduling](/guide/messaging/scheduling). | Yes when a transaction is current |

## Behaviour under failure

| Failure | What happens |
|---|---|
| Transaction rolls back | Nothing was sent; the staged row is gone. |
| Broker down | The row stays in the outbox; the relay retries. A direct publish throws instead. |
| Contract not registered | The call fails and stages nothing. |

## Security considerations

`PublishAsync` needs a caller on the scope and copies its tenant into the envelope. The user identity is not copied as an access input.

## Not built

The remote-command, topic, broadcast and request/reply members are listed in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md). See [topics](/guide/messaging/topics-and-broadcast) and [request and reply](/guide/messaging/request-reply).

## Related

- [Messaging overview](/guide/messaging/)
- [Headers and metadata](/guide/messaging/headers-and-metadata)
