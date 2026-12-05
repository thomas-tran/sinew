# Azure Service Bus

The Azure Service Bus adapter carries remote commands on queues and integration events on topics, with sessions for per-key order, native scheduling, duplicate detection and a dead-letter queue. Use it for commands with one consumer, such as `AuthorizePayment` and `VoidPayment`, and for moderate-volume events with filtered subscribers. For streams above roughly 20,000 messages per second per service, use [Kafka](/guide/transports/kafka) or [Event Hubs](/guide/transports/azure-event-hubs) instead.

## Quick start

```bash
dotnet add package Sinew.Transport.AzureServiceBus
```

```json
{
  "ConnectionStrings": {
    "Payments": "Server=tcp:shop-payments.database.windows.net;Database=payments;Authentication=Active Directory Default",
    "ServiceBus": "shop-prod.servicebus.windows.net"
  },
  "Sinew": {
    "ServiceName": "payments",
    "Store": { "Provider": "SqlServer", "ConnectionStringName": "Payments" },
    "Transports": {
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": { "payments.*": "commands" }
  }
}
```

```csharp
[Message("payments.authorize-payment", Version = 1)]
public sealed record AuthorizePayment([property: OrderingKey] Guid OrderId, decimal Amount) : ICommand;

public sealed class AuthorizePaymentHandler(IPaymentGateway gateway, IMessageContext message, IDispatcher dispatcher)
    : ICommandHandler<AuthorizePayment>
{
    public async ValueTask HandleAsync(AuthorizePayment cmd, CancellationToken ct)
    {
        var auth = await gateway.AuthorizeAsync(cmd.OrderId, cmd.Amount, message.IdempotencyKey, ct);
        await dispatcher.PublishAsync(new PaymentAuthorized(cmd.OrderId, auth.Id), ct);
    }
}
```

The checkout saga in Orders sends `AuthorizePayment`; the relay puts it on the `payments-commands` queue; Payments consumes it, and `PaymentAuthorized` goes to the `payments` topic, where the Orders subscription feeds the saga.

## When to use it

| Good fit | Poor fit |
|---|---|
| Commands with one consumer and per-message settlement | Hundreds of thousands of messages per second per service |
| Per-key order across competing consumers (sessions) | Long replay of history (Service Bus does not keep consumed messages) |
| Filtered fan-out to a handful of subscribers | Payloads above 100 MB (use claim check) |
| Native scheduling and duplicate detection | Cross-cloud deployments without Azure identity |

## Authentication

| Environment | Connection string value | Credential |
|---|---|---|
| AKS, Container Apps, Functions, App Service | `shop-prod.servicebus.windows.net` (namespace only) | `DefaultAzureCredential`: managed identity or AKS workload identity |
| User-assigned managed identity | Namespace only, plus `ManagedIdentityClientId` | That identity |
| Developer laptop against Azure | Namespace only | Your Azure CLI or Visual Studio sign-in |
| Service Bus emulator | Full connection string with `UseDevelopmentEmulator=true` | Shared access key (the emulator has no Entra ID) |
| Outside Azure (EKS, GKE) | Namespace only | Workload identity federation configured for `DefaultAzureCredential`, or pass a `TokenCredential` in code |

When the connection string contains only a namespace host name, the adapter authenticates with Microsoft Entra ID. Shared access keys are for the emulator and for tests; in production, grant the workload the `Azure Service Bus Data Sender` role on the entities it sends to and `Azure Service Bus Data Receiver` on those it reads. Pass your own credential when the default chain does not fit:

```csharp
o.AddTransport("commands", t => t.UseAzureServiceBus("ServiceBus", sb =>
{
    sb.Credential = new WorkloadIdentityCredential();
}));
```

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | Namespace host name, or a full connection string for the emulator |
| `ManagedIdentityClientId` | None | Client ID of a user-assigned managed identity |
| `Tier` | `Standard` | `Standard` or `Premium`. Sets the default `MaxMessageBytes` and whether large messages are allowed |
| `Sessions` | `Auto` | `Auto` uses sessions for ordered routes; `Always`; `Never` (ordered routes then need `.Sharded(n)`) |
| `LockDuration` | `00:01:00` | Peek-lock duration on provisioned entities, at most 5 minutes |
| `DuplicateDetectionWindow` | `00:10:00` | Broker window on provisioned entities, 20 s–7 days. `null` turns detection off |
| `MaxDeliveryCount` | `10` | Broker delivery count before native dead-lettering. Set above your retry budget so the framework decides first |
| `PrefetchCount` | `0` | Messages fetched ahead of processing. Keep low on ordered routes |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes`, `ScheduleHandOffWindow`, `MaxLeaseRenewal` |

## Topology mapping

| Logical element | Service Bus entity |
|---|---|
| Remote command family `payments` | Queue `payments-commands` |
| Integration event family `payments` | Topic `payments` |
| Subscribing service `orders` | Subscription `orders` on topic `payments`, with a correlation filter on the message type |
| Ordered route | Session-enabled queue or subscription; session ID = ordering key |
| Topic template `pricing.{Region}.{Category}` | Topic `pricing`; the resolved topic in the `Subject` property |
| `[Subscribe("pricing.au.*")]` | Subscription with a SQL filter on `Subject` (`sys.Label LIKE 'pricing.au.%'`); exact patterns use a correlation filter |
| Broadcast to all instances | Auto-delete subscription per instance |
| Sharded route `.Sharded(8)` | Queues `<name>-00` … `<name>-07`, each with one active consumer |

Envelope fields map to message properties using the CloudEvents AMQP binding: `MessageId` is the Sinew message ID, `SessionId` the ordering key, `Subject` the resolved topic, and the remaining CloudEvents attributes and extensions (tenant, causation ID, expiry) are application properties. Trace context travels in `traceparent`.

## Ordering and sessions

When a route is ordered (an `[OrderingKey]` on the message or an `o.Ordering` rule), the adapter uses a session-enabled entity and sets the session ID to the ordering key. Service Bus then delivers each session to one receiver at a time, and the consumer host runs one in-flight message per key on top.

Retries keep the order. When `AuthorizePayment` for order 42 fails with a transient error, the framework schedules the retry in the store, parks key 42 and completes the broker message. Later messages for order 42 wait in the parked lane; other sessions keep flowing. It does not abandon the message, because repeated abandons count toward `MaxDeliveryCount` and would dead-letter it outside the framework's error policy. See [partitioning](/guide/messaging/partitioning) for parking and poison policies.

## Delayed delivery and scheduling

Service Bus supports scheduled messages, so the adapter reports `NativeDelayedDelivery`. The store still owns the schedule: `ScheduleAsync(new SendCartReminder(cartId), TimeSpan.FromHours(1), ct)` writes an outbox row with a due time, and `CancelScheduledAsync` removes it in the same transaction as the order. The relay hands the message to Service Bus with a scheduled enqueue time once it is within `ScheduleHandOffWindow` (5 minutes by default). A cancellation after hand-off also cancels the broker's scheduled message by sequence number.

Retries from `ThenSchedule(...)` follow the same path.

## Duplicate detection

On Standard and Premium, duplicate detection drops a second send with the same `MessageId` inside the window (20 seconds to 7 days, default 10 minutes). Because the relay always resends the original message ID after a crash, this removes most relay duplicates before they reach a consumer.

It is an optimisation. The consumer's dedupe record (inbox row by default) stays the authority, because broker detection does not cover redelivery after a lost lock, replay from the dead-letter queue, or sends outside the window.

## Dead letters and quarantine

The framework quarantines a message when retries run out, when the contract is unknown, or when authorization fails. The database quarantine is the record you browse, replay and discard with `dotnet sinew quarantine`. The adapter also reads the native dead-letter sub-queue, so messages that Service Bus dead-letters on its own (delivery count exceeded, TTL expired) appear in quarantine with the broker's reason.

Set `MaxDeliveryCount` above the total attempts your error policy makes inline, so that Service Bus does not dead-letter a message the framework still intends to retry.

## Long handlers

Peek-lock duration is at most 5 minutes (default 1 minute). The adapter renews the lock before it expires for as long as the handler runs, up to `MaxLeaseRenewal` (30 minutes by default). If renewal fails, the handler's token is cancelled, the transaction rolls back and the message is redelivered; the lease-lost metric increments. For work longer than `MaxLeaseRenewal`, split it or hand it to a [workflow](/guide/workflows).

## Message size and claim check

| Tier | Limit |
|---|---|
| Standard | 256 KB |
| Premium | 1 MB by default, up to 100 MB over AMQP |
| Emulator | 256 KB |

The claim-check threshold is `MaxMessageBytes`, which defaults to the tier limit. Payloads above it go to Blob Storage and the envelope carries the reference; see [claim check](/guide/durability/claim-check). Leave headroom for application properties: a `PlaceOrder`-sized message is far below the limit, but an `OrderPlaced` with hundreds of lines and encryption overhead may not be.

## Multi-tenancy

| Option | How |
|---|---|
| Shared namespace (default) | Tenant travels in the envelope; consumers check it against the tenants their identity may serve |
| Namespace per tenant | The tenant catalog gives the tenant's `ServiceBus` connection; the relay and consumers use it for that tenant |
| Topic per tenant | Avoided: entity counts grow with tenants |

With tenancy on, the tenant is part of every idempotency, dedupe, ordering and saga key, so a session ID becomes `<tenant>:<orderId>`.

## Local development

The Service Bus emulator runs in a container and is wired by Aspire:

```csharp
// AppHost
var serviceBus = builder.AddAzureServiceBus("ServiceBus").RunAsEmulator();
builder.AddProject<Projects.Payments>("payments").WithReference(serviceBus);
```

Emulator limits that matter:

- Messages are capped at 256 KB, so Premium-sized payloads and claim-check thresholds cannot be tested against it.
- It has no Entra ID. The identity path, role assignments and namespace-only connection strings are tested against a real namespace.
- Entities must exist before use. `AutoProvision` creates them on startup in Development; with the Aspire integration, `WithSinewTopology()` declares them from the manifest instead.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Namespace unavailable or throttled | Relay backs off; outbox rows stay Ready. Consumers reconnect with backoff |
| Lock lost | Handler cancelled, transaction rolled back, message redelivered; the dedupe record absorbs a late commit |
| Session lock lost | All in-flight messages for that session are cancelled; the session is picked up by another receiver |
| Delivery count exceeded at the broker | Native dead-letter; mirrored into quarantine |
| Entity missing in production | Startup fails with the entity name and the topology export command |

## Testing

Use the in-memory transport for feature tests and `host.StubTransport("commands")` to keep Kafka real while replacing Service Bus. Run a small suite against a real namespace in CI for identity, Premium size limits and session behaviour, because the emulator covers neither identity nor large messages.

## Limits

| Limit | Value |
|---|---|
| Lock duration | Max 5 minutes, default 1 minute; renewed by the adapter |
| Duplicate detection window | 20 s–7 days, default 10 minutes, Standard and Premium |
| Message size | 256 KB Standard; Premium 1 MB default, up to 100 MB over AMQP |
| Ordering | Per session; startup rejects ordered routes when `Sessions` is `Never` and the route is not sharded |
| Topic filtering | Broker-side, correlation or SQL filters on `Subject` |

## Related

- [Transports overview](/guide/transports/)
- [Azure reference architecture](/guide/cloud/azure)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Scheduling](/guide/messaging/scheduling)
- [Quarantine](/guide/durability/quarantine)
- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
