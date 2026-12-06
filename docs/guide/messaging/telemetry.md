# Messaging telemetry and trace context

A message crosses a process boundary, so a trace has to cross it too, and an operator has to find one message by an identifier. This page lists what the messaging spans carry, where the trace context travels on the broker, and what a log entry written while a message is handled carries. The general setup is on the [observability](/guide/observability) page.

::: info Status
Built and tested in memory on `net10.0` and `net11.0`. No trace was followed through a real broker. Decisions: [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry), Proposed.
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
- `baggage` is not carried by Sinew.

## Log scope

A handler that the consumer host runs executes inside an `ILogger` scope with these keys, so every entry the handler writes, and the framework writes, carries them:

| Key | Value |
|---|---|
| `MessageId` | The message ID |
| `CorrelationId` | The correlation ID, when the message has one |
| `Consumer` | The consumer name |

A direct publish sends inside a scope with `MessageId` and `CorrelationId`, so a transport's own log entries carry them.

Limits: the business key is not in the scope, because a log is kept longer and read by more people than a trace and a key can be personal data. A handler registered directly on a `MessageConsumer`, without the consumer host, has no scope. The scope appears only if your logging provider supports scopes and has them switched on (the console provider needs `IncludeScopes`).

## Relay gauges

The relay reports its own state as observable gauges on the `Sinew` meter. The [metrics reference](/reference/metrics#emitted-by-the-messaging-core) lists them: `sinew.relay.leases.held`, `sinew.relay.shards.backing_off` and `sinew.relay.cycle.age`. A `sinew.relay.cycle.age` above the lease lifetime is a stalled relay. These are the per-process view the health check uses. A count of waiting messages is not built, because it needs a store query: see the limits below.

## Limits

- Not built: outbox backlog and oldest-age gauges (they need a new store query in every store), consumer gauges (in-flight deliveries, lag), the `settle` span, and saga spans.
- Whether a partner reads the configured property, and whether a broker-side tool such as Application Insights follows it, was not tested. The tests read what the in-memory transport delivers.
- Tracing across a real broker, sampling decisions made by a partner, and the cost of the extra tags were not measured.

## Related

- [Observability](/guide/observability)
- [Metrics reference](/reference/metrics)
- [Direct publish](/guide/messaging/direct-publish)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [ADR M11](/adr/M11-direct-publish-and-messaging-telemetry)
