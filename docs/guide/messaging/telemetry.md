---
title: Messaging telemetry and trace context
description: Spans, metrics, trace context headers and log scopes of messaging.
type: reference
area: messaging
verified: 5457b84
---

# Messaging telemetry and trace context

A message crosses a process boundary, so a trace has to cross it too, and an operator has to find one message by an identifier. This page lists what the messaging spans carry, where the trace context travels on the broker, and what a log entry written while a message is handled carries. The general setup is on the [observability](/guide/observability) page.

::: info Status
Built and tested in memory on `net10.0` and `net11.0`. No trace was followed through a real broker. Decisions: [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry), Accepted.
:::

## Span tags

The `create`, `publish` and `process` spans carry these tags. Span tags are not metric tags: a message ID is fine on a span and is never a metric tag.

| Tag | On | Value |
|---|---|---|
| `messaging.message.id` | `create`, `publish`, `process` | The message ID |
| `messaging.message.conversation_id` | the same | The correlation ID. Absent when the message has none |
| `sinew.business_key.name`, `sinew.business_key.value` | the same | The business key. Absent when the message has none |
| `sinew.producer` | the same | The envelope source. On `create` and `publish` this is `/services/{ServiceName}`. On `process` it is the producer the wire profile read, so for the plain-properties profile it is the value of the `Producer` property |
| `sinew.attempt` | `process` | The delivery count, starting at 1 |

The producer name that a plain-properties profile writes (`ProducerName`) is not visible to the producing service's own spans, which show the envelope source. The business key value is whatever your application chose. If you key by an email address or a name, the trace then holds it. Key by an opaque ID.

## Where the trace context travels

The trace context goes in a broker property. The default is `traceparent`, with `tracestate` next to it. Some brokers and partners expect another name. The Azure Service Bus client, for example, uses `Diagnostic-Id` for the trace parent. Name the properties once and every route uses them, whatever its wire profile:

<<< @/../samples/DocSamples/Telemetry.cs#trace-context-property{csharp}

How it works, and what it does not do:

- Only the name on the wire changes. The outbox keeps the context under `traceparent` in the stored envelope, so rows staged before you changed the name are sent with the new name, and a rename needs no migration.
- On receive, the configured property is read back and the consumer span continues the trace. The configured name does not appear in the handler's envelope headers.
- Setting `TraceStateProperty` to `null` drops the trace state. A trace state your producer sets is then not sent.
- A message that already writes the chosen name for another value is refused at staging, and a direct publish refuses it too. For example, a plain-properties profile with a business key named `Diagnostic-Id`. The error names the property.
- The names apply to every route. A single route cannot use another name.
- A partner that sends the context under a name you did not configure is not linked: its messages start a trace of their own.
- `baggage` is carried only if you turn on `PropagateBaggage` (see [Baggage](#baggage)).

## Log scope

A handler that the consumer host runs executes inside an `ILogger` scope with these keys, so every entry the handler writes, and the framework writes, carries them:

| Key | Value |
|---|---|
| `MessageId` | The message ID |
| `CorrelationId` | The correlation ID, when the message has one |
| `Consumer` | The consumer name |

A direct publish sends inside a scope with `MessageId` and `CorrelationId`, so a transport's own log entries carry them.

Limits: the business key is not in the scope, because a log is kept longer and read by more people than a trace and a key can be personal data. A handler registered directly on a `MessageConsumer`, without the consumer host, has no scope. The scope appears only if your logging provider supports scopes and has them switched on (the console provider needs `IncludeScopes`).

## Settle and saga spans

| Span | Kind | Started by | Tags |
|---|---|---|---|
| `settle {queue}` | Client | The transport, around the broker call that completes, retries or rejects a message | `messaging.operation.type = settle`, `messaging.destination.name`, `sinew.settlement` (`complete`, `retrylater`, `reject`) |
| `saga {saga}` | Internal | The saga runtime, one per attempt, under the `process` span | `sinew.saga`, `sinew.saga.correlation_id`, `sinew.saga.trigger` (`message`, `timeout`), `sinew.attempt`, `sinew.saga.outcome` |

The consumer decides how to settle and returns; the transport makes the broker call after the `process` span has ended. The `settle` span therefore is not a child of `process`: it joins the trace of the publisher through the `traceparent` the message carries, so it appears next to `create`, `send` and `process` in one trace. A transport that renames the trace property (`ConfigureTraceContext`) still works for the consumer and the saga, but its `settle` span starts a new trace unless the transport reads the renamed property, and the in-memory and Storage Queues transports read only `traceparent`. Transports opt in by calling `TransportActivities.StartSettle`; a transport that does not, has no `settle` span. The in-memory and Storage Queues transports call it; the Service Bus transport and the Functions adapter do not, so they have none.

`sinew.saga.outcome` is one of `started`, `continued`, `completed`, `timeout`, `late` (handled on a completed saga), `duplicate`, `stale-timeout`, `not-found` and `conflict`. A conflict ends that span and the retry starts another, so a conflicted step shows as two spans with `sinew.attempt` 1 and 2. The correlation ID is a business identifier; if it is personal data, use an opaque ID.

## Baggage

W3C baggage is not sent by default, because it is application data that would travel to every consumer of the message, whoever they are. `ConfigureTraceContext(trace => trace.PropagateBaggage = true)` writes the baggage of the current activity into the `baggage` propagated header at staging and direct publish, and restores it on the `process` span, so a handler sees it in `Activity.Current.Baggage`.

<<< @/../samples/DocSamples/Retention.cs#baggage{csharp}

At most 8 KiB is sent; members beyond that are dropped whole. A malformed incoming member is skipped. Member properties (the part after a semicolon) are not kept. Only the consumer host and a consumer built from it restore baggage: a `MessageConsumer` you create yourself does not. The baggage is stored in the outbox row, so it is whatever it was at staging, not at sending.

## Relay and backlog gauges

The relay reports its own state as observable gauges on the `Sinew` meter. The [metrics reference](/reference/metrics#outbox-and-relay) lists them: `sinew.relay.leases.held`, `sinew.relay.shards.backing_off` and `sinew.relay.cycle.age`. A `sinew.relay.cycle.age` above the lease lifetime is a stalled relay. These are the per-process view the health check uses. Waiting messages need a store query, so they come from a sampler: `sinew.outbox.backlog` (rows due and not sent) and `sinew.outbox.oldest_age` (how long the oldest has waited past its due time), read from the last sample taken every `BacklogSampleInterval` (15 s) by an instance that runs the relay. Several instances report the same number, so take the maximum. The consumer gauges are `sinew.consumer.in_flight` (deliveries being handled now) and `sinew.consumer.backlog` (messages waiting in the source, for transports that can report it: Storage Queues does, with the approximate count, which includes leased messages and lags). A store or transport that cannot report a backlog has no value for the gauge, not zero.

## Limits

- Not built: the producer name a wire profile writes on the producing span. The span shows the envelope source, `/services/{ServiceName}`; showing the profile's own producer would need an additive member on `IWireProfile`, and the value depends on the profile and the message, so it was left out. Consumer backlog for the Service Bus and in-memory transports.
- Whether a partner reads the configured property, and whether a broker-side tool such as Application Insights follows it, was not tested. The tests read what the in-memory transport delivers.
- Tracing across a real broker, sampling decisions made by a partner, and the cost of the extra tags were not measured.

## Related

- [Observability](/guide/observability)
- [Metrics reference](/reference/metrics)
- [Direct publish](/guide/messaging/direct-publish)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry)
