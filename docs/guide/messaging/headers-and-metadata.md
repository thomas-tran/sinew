# Headers and metadata

Every message travels in an envelope: the payload plus metadata such as its ID, type, tenant, correlation and causation IDs, ordering key and trace context. The envelope follows CloudEvents 1.0, so services written in other languages can read it. In handlers you read the metadata through `IMessageContext`; on the way out you add headers through `PublishOptions` and choose which incoming headers flow on to outgoing messages.

## Quick start

```csharp
public sealed class AuthorizePaymentHandler(IPaymentGateway gateway, IMessageContext message, IDispatcher dispatcher, ILogger<AuthorizePaymentHandler> log)
    : ICommandHandler<AuthorizePayment>
{
    public async ValueTask HandleAsync(AuthorizePayment cmd, CancellationToken ct)
    {
        log.LogInformation("Authorizing {OrderId} (message {MessageId}, attempt {Attempt}, correlation {CorrelationId})",
            cmd.OrderId, message.MessageId, message.Attempt, message.CorrelationId);

        // Same key on every retry: the gateway returns the first authorization instead of charging twice
        var auth = await gateway.AuthorizeAsync(cmd.OrderId, cmd.Amount, message.IdempotencyKey, ct);

        // Correlation and causation are set on the outgoing event automatically
        await dispatcher.PublishAsync(new PaymentAuthorized(cmd.OrderId, auth.Id), ct);
    }
}
```

```csharp
// Let the shopper's channel flow from the HTTP request into every message it causes
builder.Services.AddSinew(o => o.Propagate.Headers("x-channel", "x-experiment"));
```

## The envelope

Fields follow CloudEvents 1.0. The required attributes are always present; Sinew adds its own as CloudEvents extensions.

| Field | CloudEvents | Example | Meaning |
|---|---|---|---|
| `id` | Required | `01937a2e-5b1c-7c2a-9f4e-3d2a1b0c9e8f` | Message ID, UUIDv7, assigned when staged, never regenerated |
| `source` | Required | `/services/orders` | The producing service |
| `specversion` | Required | `1.0` | CloudEvents version |
| `type` | Required | `orders.order-placed` | The stable `[Message]` name |
| `time` | Optional | `2026-12-05T09:30:12.123Z` | When the message was staged |
| `dataschema` | Optional | Message name and version | Schema version used to pick the reader |
| `datacontenttype` | Optional | `application/json` | Codec (JSON, Protobuf, MessagePack, Avro) |
| `subject` | Optional | `pricing.au.electronics` | Resolved topic, when the message has one |
| `correlationid` | Extension | UUIDv7 | The business flow this message belongs to |
| `causationid` | Extension | UUIDv7 | The message that caused this one |
| `tenant` | Extension | `seller-42` | Tenant; validated by the receiver |
| `orderingkey` | Extension | `7f6c...` | Ordering key, when the message has one |
| `expiresat` | Extension | `2026-12-05T09:35:12Z` | Absolute expiry, when set |
| `originregion`, `cell` | Extension | `australiaeast`, `cell-3` | Where the message was produced; used for the replication loop guard |
| `replyto` | Extension | Reply queue address | Only on `RequestAsync` requests |

Trace context travels in each transport's native W3C `traceparent` (and `tracestate`) header, not in a CloudEvents extension, so tracing tools that know the broker pick it up directly. W3C `baggage` travels the same way.

Each adapter maps these fields to broker headers using the CloudEvents protocol bindings for Kafka, AMQP, MQTT and HTTP. On Kafka, for example, attributes become `ce_`-prefixed headers (`ce_id`, `ce_type`, `ce_tenant`). The exact spelling per transport is on the [envelope design page](/design/envelope-and-codecs).

The payload is stored as bytes and sent unchanged. The consumer hashes those bytes to detect a message ID reused with different content (quarantined as `IdConflict`). No .NET type names appear on the wire; the receiver resolves `type` and `dataschema` against its manifest allowlist.

## IMessageContext

Inject `IMessageContext` into any handler, behavior or hook to read the current message's metadata.

| Property | Type | In a consumer | In a local dispatch |
|---|---|---|---|
| `MessageId` | `Guid` | The envelope `id` | A new UUIDv7 per dispatch |
| `CorrelationId` | `Guid` | From the envelope | Inherited from the outer dispatch, or started here |
| `CausationId` | `Guid` | The ID of the message that caused this one | The outer dispatch's message ID |
| `Tenant` | `string?` | From the envelope, after validation | From the caller context |
| `Attempt` | `int` | 1 on first delivery, then 2, 3... across inline and scheduled retries | 1 |
| `IdempotencyKey` | `string` | Derived from message ID and handler; the same on every attempt | Derived from message ID and handler |
| `Headers` | `IReadOnlyDictionary<string,string>` | Envelope headers, including custom ones | Headers set by the entry adapter and propagation |
| `ReceivedAt` | `DateTimeOffset` | When the consumer received this delivery | When the dispatch started |
| `Transport` | `string?` | Transport name, for example `events` | `null` |

### IdempotencyKey

`IdempotencyKey` is the key to pass to anything outside your transaction: a payment gateway, an email provider, a carrier API. It is stable across retries and redeliveries, and different for each handler of the same message, so two handlers of `OrderPlaced` never collide.

For providers that accept idempotency keys, pass it on every call (analyzer SNW0204 warns when a handler on a durable route calls `HttpClient` without it). For providers that do not, record your intent in your own transaction before the call and confirm it after. See [idempotency](/guide/durability/idempotency).

### Attempt

Use `Attempt` for logging and for decisions such as "on the third attempt, use the backup gateway". Do not use it to decide whether to apply an effect; the dedupe record already does that.

## Correlation and causation

Two IDs describe how messages relate:

- **Correlation ID** groups every message in one business flow. It is set once, at the entry point, and copied unchanged to every message that follows.
- **Causation ID** points to the direct parent: the ID of the message being handled when this one was created.

For a checkout:

| Message | MessageId | CausationId | CorrelationId |
|---|---|---|---|
| `PlaceOrder` (HTTP) | A | — | A |
| `OrderPlaced` | B | A | A |
| `StockReserved` (Inventory) | C | B | A |
| `AuthorizePayment` (saga) | D | C | A |
| `PaymentAuthorized` (Payments) | E | D | A |
| `OrderConfirmed` (saga) | F | E | A |

At an entry point, the correlation ID is the ID of the first dispatch. Correlation and causation are always present, even when tracing is sampled out, so you can find every message of one checkout in logs and in the quarantine by correlation ID alone. Traces show timing; correlation shows membership.

You do not set either ID. The dispatcher copies them from `IMessageContext` when it stages a message, in handlers, sagas and hooks alike.

## Custom headers

Add headers to one outgoing message with `PublishOptions.Headers`:

```csharp
await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total),
    o => o.Headers["x-sales-channel"] = "marketplace-app", ct);
```

Rules:

- Header names are case-insensitive and are sent lowercased.
- Reserved names are rejected with `ArgumentException`: every CloudEvents attribute and extension above, `traceparent`, `tracestate` and `baggage`.
- Headers are not encrypted by `[Encrypted]`, which encrypts the payload only, because brokers and routers must read headers. Never put personal data or secrets in a header.
- Header size counts toward the transport's message size limit.

Prefer a property on the message over a header when the handler's logic depends on the value. Headers are for cross-cutting metadata: channel, experiment, client version.

## Header propagation

By default, custom headers on an incoming message do **not** flow to the messages its handler sends. Propagation is an allowlist:

```csharp
o.Propagate.Headers("x-channel", "x-experiment");
```

With this, an `x-channel: mobile` header on the HTTP request that placed the order is copied to `OrderPlaced`, from there to `StockReserved`, `AuthorizePayment` and so on, through every hop, unless a publish sets a different value explicitly.

| Flows automatically | Flows only if allowlisted | Never flows |
|---|---|---|
| Correlation ID, causation (recomputed), tenant, trace context, W3C baggage | Custom headers (`x-channel`, `x-experiment`) from HTTP requests and incoming messages | Credentials: `authorization`, `cookie`, `proxy-authorization`, API keys and bearer tokens |

Allowlisting a credential header is a startup error. Identity crosses services through each transport's own workload identity, never through forwarded user tokens (see [access](/guide/security/access)).

W3C baggage flows automatically because OpenTelemetry expects it to. Treat baggage as visible to every downstream service and broker: never put personal data in it.

## Tenant

The tenant is part of the caller context, set by the entry adapter's tenant resolver (claim, header, subdomain or route). It travels in the `tenant` envelope extension:

1. The producer stamps the current tenant on every message it stages.
2. The receiving consumer host checks the tenant against the tenants its workload identity may serve. A message for a tenant it may not serve is quarantined, not handled.
3. The handler sees it in `IMessageContext.Tenant` and `ICallerContext.Tenant`; tenant-aware stores resolve the right database or row-level-security context from it.
4. Idempotency receipts, dedupe records, ordering keys and saga correlation all include the tenant.

You cannot set the tenant through a header. To act for another tenant, a `System` caller uses `dispatcher.ForTenant(id)`, which is audited. See [multi-tenancy](/guide/multi-tenancy).

## Interop

Because the envelope is CloudEvents, non-.NET services can produce and consume Sinew messages directly. For services still on MassTransit or NServiceBus, envelope mappers (`Sinew.Interop.*`) translate their headers in both directions during a migration. Raw JSON without an envelope is accepted from producers that cannot set headers, with the type taken from the route.

## Header size limits

A sender controls every header of a message, so the receiver checks sizes before it builds the envelope. `EnvelopeLimits` holds three limits, and the defaults are far above what Sinew writes (about 25 headers, short values):

| Limit | Default | Counts |
|---|---|---|
| `MaxHeaderCount` | 256 | All headers of the message, envelope attributes and propagated headers together |
| `MaxHeaderNameLength` | 256 | Characters (UTF-16 code units) in one header name |
| `MaxHeaderValueLength` | 8192 | Characters in one header value |

Identifiers (message, correlation and causation ID, business key) keep their own limit of 128 characters. To change the limits, give the consumer a profile made with `CloudEventsWireProfile.Create(new EnvelopeLimits { ... })` through `UseWireProfile`. Limits apply to messages read from a transport. Sinew does not stop a sender from staging a header over the limit; the receiver quarantines that message. A refused message is counted like any other `InvalidEnvelope` rejection. There is no separate metric. The plain-properties profile in `Sinew.Interop` has no size limits of its own.

## Failure behaviour

| Problem | Behaviour |
|---|---|
| Unknown `type` or `dataschema` | Rejected before deserialization; quarantined as `UnknownContract` |
| Same `id`, different payload hash | Quarantined as `IdConflict` |
| Tenant not served by this consumer, or unknown or suspended | Quarantined |
| `expiresat` in the past | Quarantined as `Expired` |
| Missing required CloudEvents attribute | Quarantined as `InvalidEnvelope` |
| More headers, a longer header name or a longer header value than the limits below | Quarantined as `InvalidEnvelope`; the reason gives the size and the limit, never the name or value |
| Reserved header set in `PublishOptions.Headers` | `ArgumentException` at publish |
| Credential header allowlisted for propagation | Startup error |

## Testing

`IMessageContext` is filled in by the test host as it would be in production, including `Attempt` and `IdempotencyKey` across retries:

```csharp
[Fact]
public async Task Gateway_receives_the_same_idempotency_key_on_retry()
{
    await using var host = await TestHost.StartAsync(s => s.AddPaymentsModule().AddSingleton<IPaymentGateway>(gateway));
    gateway.FailNext(new HttpRequestException("timeout"));

    await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new AuthorizePayment(orderId, 120m)));

    gateway.Calls.Should().HaveCount(2);
    gateway.Calls.Select(c => c.IdempotencyKey).Distinct().Should().ContainSingle();
}
```

To assert propagation, deliver a message with an allowlisted header and record `IMessageContext.Headers` in a test handler of the downstream message. For handler unit tests without a host, pass any `IMessageContext` implementation (a small fake with fixed values is enough).

## Related

- [Messages and contracts](/guide/messages)
- [Idempotency](/guide/durability/idempotency)
- [Multi-tenancy](/guide/multi-tenancy)
- [Observability](/guide/observability)
- [Envelope and codecs design](/design/envelope-and-codecs)
- [Payload encryption](/guide/security/encryption)
