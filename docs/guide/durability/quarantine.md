# Quarantine

Quarantine is where a message goes when it cannot be processed and retrying will not help: it ran out of retries, it is invalid, it expired, or it should never have been sent. Quarantined messages are kept in your service's own message store with a reason, so an operator can browse them, group them by cause, fix the cause, and then replay or discard them. Nothing is dropped silently.

::: warning Status
What is built is smaller than this page describes. Built: `QuarantineRejected` on a subscription, the `quarantine` table in the in-memory and PostgreSQL stores, and `QuarantineService` with `ListAsync`, `GetAsync`, `ReplayAsync` and `DiscardAsync`. Replay runs the stored message through the consumer that rejected it, with the dedupe record kept. Not built: `MapQuarantineEndpoints`, `IQuarantineOperations`, the CLI, fingerprints and grouping, the `KeyParked` and `Replaying` states, rate-limited replay and the three `Sinew.Quarantine.*` policies. A built example with hand-written admin endpoints is in the [Aspire shop design](/guide/samples/aspire-shop-design#quarantine-and-replay).
:::

## What is built today: access

`QuarantineService` is an operator API with no authorization. `ListAsync`, `GetAsync`, `ReplayAsync` and `DiscardAsync` do not check who calls them, they see entries of every tenant unless you filter, and the `actor` string you pass is recorded as given, not authenticated. Protect the endpoint or tool that calls the service, as the [Aspire shop sample](/guide/samples/aspire-shop-design#quarantine-and-replay) does with an authorization policy of its own.

`QuarantineQuery.Tenant` narrows a listing to one tenant (the empty string selects entries that have no tenant; `null` lists every tenant). It is a filter, not an access check: the service does not know who is asking, so your endpoint must decide which tenant a caller may pass. `GetAsync`, `ReplayAsync` and `DiscardAsync` take an ID and do not filter by tenant. If each tenant has its own administrators, read the entry with `GetAsync`, compare its `Tenant` with the caller's, and only then replay or discard.

The rest of this page mixes built and planned behaviour. Sections that describe planned behaviour start with a "Not built" box. The `Sinew.Quarantine.*` policies named there are not defined by Sinew today. Plan on them only as a design.

Use this page to set up quarantine operations for a service and to learn how replay behaves. Retry policies that decide *when* a message is quarantined are on the [error handling page](/guide/handlers/error-handling).

## Quick start

::: warning Not built
Everything in this quick start is a design target. `MapQuarantineEndpoints`, the `Sinew.Quarantine.*` policies and `dotnet sinew quarantine` do not exist yet. Today, call `QuarantineService` from your own endpoint or tool and protect it yourself.
:::

Quarantine is always on for durable routes. To operate it, expose the admin endpoints behind access policies and use the CLI.

```csharp
builder.Services.AddSinew(o =>
{
    o.UseSqlServer(connectionStringName: "Payments");
    o.Errors.For<AuthorizePayment>()
        .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
        .On<ContractException>().Quarantine();
});

builder.Services.AddAuthorization(a =>
{
    a.AddPolicy("Sinew.Quarantine.Read",    p => p.RequireRole("payments-support", "payments-oncall"));
    a.AddPolicy("Sinew.Quarantine.Replay",  p => p.RequireRole("payments-oncall"));
    a.AddPolicy("Sinew.Quarantine.Discard", p => p.RequireRole("payments-oncall"));
});

var app = builder.Build();
app.MapQuarantineEndpoints("/ops/quarantine");
```

```bash
dotnet sinew quarantine list --endpoint https://payments.internal/ops/quarantine --group-by fingerprint
```

## Why messages are quarantined

Every entry has exactly one reason code.

| Reason | Cause | Typical fix | Replay after fix? |
|---|---|---|---|
| `RetriesExhausted` | Transient failures outlasted the retry budget | Restore the dependency (payment gateway, carrier API) | Yes |
| `ErrorAction` | An error policy chose `Quarantine()` for this exception, such as `ContractException` | Fix the handler or the data | Yes |
| `Invalid` | Validation or a before hook returned `Invalid` | Usually a producer bug; fix the producer | Rarely; discard and let the producer resend |
| `NotFound` | A before hook returned `NotFound` (for example, `CancelOrder` for an unknown order) | Check ordering or data | Sometimes |
| `UnknownContract` | Message type or version not in this service's manifest | Deploy the reader first, then replay | Yes |
| `IdConflict` | Same message ID seen with a different payload | Fix the producer that reused the ID | No: discard |
| `Expired` | `[Expires]` passed before processing (a flash-sale price hold) | None; working as designed | No |
| `AccessDenied` | The producer's workload identity may not call this route, or the tenant is outside the consumer's scope | Fix the access policy or the producer | After an approved policy change |
| `UnknownTenant` | Tenant missing from the catalog, or suspended | Onboard or reactivate the tenant | Yes |
| `ClaimCheckMissing` | The claim-check blob was deleted or unreadable | Restore the blob, or discard | If restored |
| `DecryptionFailed` | The data key could not be unwrapped (key disabled, wrong region) | Restore key access | Yes |
| `BrokerDeadLettered` | The broker dead-lettered the message itself (delivery count, TTL) and it was imported | Depends on the broker reason | Usually |

Access denials and invalid messages are quarantined on the first attempt and never retried, because retrying cannot change the outcome.

## What an entry contains

| Field | Notes |
|---|---|
| Quarantine ID, message ID | The message ID is the original one and is kept on replay |
| Consumer and route | Which handler failed, for example `ReserveStock` on `orders.order-placed` |
| Tenant | Present when tenancy is on; every query is scoped by it |
| Reason, exception type, message, stack trace | Stack traces are trimmed to your code |
| Fingerprint | Hash of exception type plus top frame in your code |
| Attempts, first and last failure time, replay count | |
| Envelope headers and payload bytes | Payload stays encrypted if the message is `[Encrypted]`; `[PersonalData]` fields are redacted in views |
| State | `Quarantined`, `KeyParked`, `Replaying`, `Replayed`, `Discarded` |

The quarantine table lives in the consumer's own store, next to the inbox, so a quarantine write commits atomically with settling the dedupe state. Its definition is in [message store schema](/design/message-store-schema).

## Browsing

::: warning Not built
`IQuarantineOperations` is not built. Use `QuarantineService.ListAsync` and `GetAsync`; they apply no access policy and no audit.
:::

From code, inject `IQuarantineOperations`. It applies the same access policies and audit as the endpoints.

```csharp
public sealed class QuarantineDashboard(IQuarantineOperations quarantine)
{
    public ValueTask<QuarantinePage> RecentPaymentFailuresAsync(CancellationToken ct) =>
        quarantine.QueryAsync(new QuarantineQuery
        {
            Route  = "payments.authorize-payment",
            Reason = QuarantineReason.RetriesExhausted,
            Since  = DateTimeOffset.UtcNow.AddHours(-6),
            Take   = 50,
        }, ct);
}
```

`QuarantineQuery` filters by route, consumer, reason, tenant, fingerprint, state, message type and time range. Results are paged with a continuation token.

## Grouping by fingerprint

::: warning Not built
Fingerprints, grouping and the `quarantine` CLI commands are not built.
:::

A gateway outage can quarantine thousands of `AuthorizePayment` messages. You want one line, not thousands. The fingerprint is the exception type plus the top stack frame in your code, so all messages that failed the same way share one.

```bash
dotnet sinew quarantine list --endpoint https://payments.internal/ops/quarantine \
  --since 6h --group-by fingerprint
```

```text
FINGERPRINT  COUNT  REASON            ROUTE                        EXCEPTION                                      FIRST   LAST
a41f9c02     3,812  RetriesExhausted  payments.authorize-payment   HttpRequestException at GatewayClient.Auth...  09:02   09:31
7be0d113        14  ErrorAction       payments.authorize-payment   ContractException at AuthorizePaymentHa...     08:15   09:40
c9e2204a         2  IdConflict        payments.void-payment        —                                              09:12   09:12
```

`IQuarantineOperations.GroupAsync(query, QuarantineGrouping.Fingerprint, ct)` returns the same groups. You can also group by `Reason`, `Route`, `Tenant` or `MessageType`.

## Replay

Replay runs a quarantined message through the **same consumer that failed**, inside the consuming service, with its original message ID. It does not republish to the broker, so other subscribers of the topic are not affected.

The `Replaying` state, rate-limited replay and replay by fingerprint in the text below are not built; replay by entry through `QuarantineService.ReplayAsync` is.

What replay does, in order:

1. Marks the selected entries `Replaying`.
2. Re-checks the contract, tenant and access policy, exactly as for a new message. A replay never bypasses the checks that quarantined it.
3. Runs the consumer pipeline with dedupe on. If the message was in fact processed earlier, the dedupe record drops it and the entry becomes `Replayed`.
4. On success, marks the entry `Replayed`. On failure, the route's error policy applies again; a message that ends in quarantine again keeps its entry and increments the replay count.

```bash
# Replay one fingerprint at 20 messages per second, stop if 10 fail again
dotnet sinew quarantine replay --endpoint https://payments.internal/ops/quarantine \
  --fingerprint a41f9c02 --rate 20 --stop-after-failures 10 \
  --reason "Gateway restored after INC-4821"

# Preview what a selection would replay
dotnet sinew quarantine replay --endpoint https://payments.internal/ops/quarantine \
  --route payments.authorize-payment --reason RetriesExhausted --since 6h --dry-run
```

```csharp
var operation = await quarantine.ReplayAsync(
    QuarantineSelection.ByFingerprint("a41f9c02"),
    new ReplayOptions { MaxPerSecond = 20, StopAfterFailures = 10, Reason = "Gateway restored after INC-4821" },
    ct);
```

Replays are long-running operations. Each returns an operation ID you can poll (`GET /ops/quarantine/operations/{id}`) or cancel.

| Option | Default | Meaning |
|---|---|---|
| `MaxPerSecond` (`--rate`) | `Quarantine:ReplayMaxPerSecond` (50) | Replay rate limit; protects the dependency you just restored |
| `StopAfterFailures` | `10` | Stop the operation when this many replays fail again |
| `Reason` | required | Free text, stored in the audit record |
| `DryRun` (`--dry-run`) | `false` | Count and list the selection without replaying |

**Ordered routes.** On a route with an `[OrderingKey]` and the default `OnPoison.ParkKey` policy, a failing message blocks its key and shows in quarantine with state `KeyParked`. Replaying it retries the message; on success the key resumes with the messages that waited behind it. Discarding it releases the key. See [partitioned processing](/guide/messaging/partitioning).

**Replay order.** Within one selection, entries are replayed in original message-ID order (UUIDv7, so creation order). Keep this in mind when replaying several message types for the same order.

### What replay guarantees

Replay is effectively once for store effects inside the inbox window, and at least once outside it. A message that was quarantined after a failure has no inbox record, because the handler's transaction and the inbox record roll back together, so the first replay runs the handler. The inbox check matters in one case: the handler committed, the process died before the quarantine entry was resolved, and the entry is replayed again. Inside the retention window the inbox reports a duplicate and the handler does not run twice. After the window (at least one hour, set by the retention options) the handler can run again. A message with an expiry cannot be replayed once it has expired, because replay goes through the same `Expired` check.

## Discard

Discard marks entries `Discarded`. It requires a reason and is always audited. The entry and its payload are kept until retention expires, so a discard can be reviewed later; it cannot be undone into a replay.

```bash
dotnet sinew quarantine discard --endpoint https://payments.internal/ops/quarantine \
  --fingerprint c9e2204a --reason "Duplicate IDs from webhook bridge bug, fixed in 2.3.1"
```

Use `Discard()` as an error action when you knowingly drop a message at runtime; it is audited in the same way.

## Access control and audit

::: warning Not built
Nothing in this section is built. The three `Sinew.Quarantine.*` policies, `Sinew.Quarantine.ReadPayload`, `AsSystem(reason)`, the audit record and the conformance-kit authorization check are a design for a later release. See "What is built today: access" above for what the service does now.
:::

- **Three policies**, all required to be defined when the endpoints are mapped: `Sinew.Quarantine.Read`, `Sinew.Quarantine.Replay`, `Sinew.Quarantine.Discard`. Viewing decrypted payloads needs a fourth, `Sinew.Quarantine.ReadPayload`; without it, views show headers and a redacted payload.
- **Scoped operators.** When tenancy is on, an operator's tenant claim limits what they can see and replay. A platform operator without a tenant claim must call through `AsSystem(reason)`, which is audited.
- **Audit record** for every replay and discard: actor (user or workload), caller kind, selection, reason, count, outcome per entry, start and end time. Audit records are retained separately from quarantine entries and are not deleted by quarantine retention.
- **Replay authorization** is part of the conformance kit: a replay request from a caller without the policy, or for another tenant, must be refused.

## Admin endpoints

::: warning Not built
`MapQuarantineEndpoints` and the routes below are not built. Write your own endpoints over `QuarantineService`.
:::

`app.MapQuarantineEndpoints(prefix)` maps these routes. They appear in the [manifest](/guide/security/manifest), so CI sees if a service exposes them.

| Method and path | Policy | Purpose |
|---|---|---|
| `GET {prefix}` | Read | Query entries (same filters as `QuarantineQuery`) |
| `GET {prefix}/groups?by=fingerprint` | Read | Grouped counts |
| `GET {prefix}/{id}` | Read (payload needs ReadPayload) | One entry with headers and error detail |
| `POST {prefix}/replay` | Replay | Start a replay operation for a selection |
| `POST {prefix}/discard` | Discard | Discard a selection |
| `GET {prefix}/operations/{id}` | Read | Progress of a replay or discard |
| `DELETE {prefix}/operations/{id}` | Replay | Cancel a running replay |

The CLI talks to these endpoints, never to the database, so the same policies and audit apply. It authenticates with your normal developer credential (Entra ID, AWS SSO or `gcloud` login) through the `--endpoint` host's configured scheme.

## Retention

| Key (`Sinew:Quarantine:*`) | Default | Meaning |
|---|---|---|
| `RetentionDays` | `30` | Entries in any state older than this are deleted |
| `ReplayMaxPerSecond` | `50` | Default replay rate |
| `MaxSelectionSize` | `10000` | Largest replay or discard in one operation |
| `MirrorNativeDeadLetters` | `true` | Import broker dead-letter queues into quarantine |

Entries are deleted by time partition, like other framework tables. If quarantine keeps growing, that is an incident, not a retention problem: alert on quarantine growth per route, not on absolute size.

## Native dead-letter queues

The database quarantine is the record. Native dead-letter queues are mirrored into it so operators have one place to look.

| Transport | Native dead-letter | How it is handled |
|---|---|---|
| Azure Service Bus | DLQ per queue and subscription | The adapter reads the DLQ, imports each message as `BrokerDeadLettered` with the broker's reason, then completes it in the DLQ |
| RabbitMQ | Dead-letter exchange | The adapter binds a queue to the DLX and imports from it |
| Kafka share groups (4.4+) | Dead-letter topic | Imported from the topic |
| Kafka share groups on Amazon MSK (Kafka 4.2 and earlier) | None | Store quarantine is the only dead-letter record |
| Kafka consumer groups | None | Nothing to mirror; the framework quarantines directly |
| Amazon SQS | Redrive policy DLQ | Imported from the DLQ |
| Google Pub/Sub | Dead-letter topic, best-effort and possibly out of order | Imported; ordered routes never rely on it (the adapter parks in the store instead) |

When the framework itself quarantines a message, it writes the entry and settles the broker message as complete, so the message does not also land in the native DLQ. Messages reach a native DLQ only when the broker decides on its own, for example after the Service Bus maximum delivery count during repeated process crashes.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Store unavailable when quarantining | The broker message is not settled; it is redelivered later. Nothing is lost |
| Replay fails again | The error policy runs; the entry returns to `Quarantined` with replay count incremented |
| Replay of a message already processed | Dropped by dedupe; entry marked `Replayed` |
| Operator lacks the policy | 403; the attempt is audited |
| Replay hits the failure limit | Operation stops; remaining entries stay `Quarantined` |
| Retention deletes an entry not yet handled | Lost to operations, but its audit and metrics remain; size retention to your on-call response time |

## Testing

```csharp
[Fact]
public async Task Contract_errors_are_quarantined_and_can_be_replayed()
{
    await using var host = await TestHost.StartAsync(s => s.AddPaymentsModule());
    var gateway = host.Services.GetRequiredService<FakePaymentGateway>();
    gateway.FailWith(new ContractException("currency missing"));

    await host.DeliverAsync(new AuthorizePayment(orderId, 59.90m));

    var entry = host.Quarantined().Should().ContainSingle().Subject;
    entry.Reason.Should().Be(QuarantineReason.ErrorAction);

    gateway.Succeed();
    var quarantine = host.Services.GetRequiredService<IQuarantineOperations>();
    await host.ExecuteAndWaitAsync(() => quarantine.ReplayAsync(
        QuarantineSelection.ById(entry.QuarantineId), new ReplayOptions { Reason = "test" }, default));

    host.Published<PaymentAuthorized>().Should().ContainSingle();
}
```

Test replay authorization by resolving `IQuarantineOperations` in a scope with `TestCaller.User(id)` that lacks the replay policy and asserting the call is denied.

## Related

- [Error handling](/guide/handlers/error-handling)
- [Durable messaging](/guide/durability/)
- [Idempotency](/guide/durability/idempotency)
- [Partitioned processing](/guide/messaging/partitioning)
- [Diagnostics CLI](/guide/diagnostics)
- [Observability](/guide/observability)
