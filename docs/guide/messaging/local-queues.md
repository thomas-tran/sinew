# Local queues

A local queue runs an event handler in the background, inside the same service, instead of inline with the code that published the event. Use it when the caller should not wait for the work (sending the order confirmation email, awarding loyalty points), when the work needs its own parallelism limit, or when it must survive a restart. Local queues replace `Task.Run`, `Channel<T>` plumbing and hand-written `BackgroundService` loops for in-process background work.

## Quick start

```csharp
// A local event in the Orders service, published when checkout completes
[Message("orders.checkout-completed", Version = 1)]   // needed because durable queues store it
public sealed record CheckoutCompleted(Guid OrderId, Guid CustomerId, decimal Total) : IEvent;

// Durable: survives restarts; retried; quarantined on poison
[LocalQueue("emails", MaxParallelism = 8, Mode = LocalQueueMode.Durable)]
public sealed class SendOrderConfirmationEmail(IEmailSender email, IMessageContext message)
    : IEventHandler<CheckoutCompleted>
{
    public ValueTask HandleAsync(CheckoutCompleted evt, CancellationToken ct) =>
        email.SendOrderConfirmationAsync(evt.OrderId, idempotencyKey: message.IdempotencyKey, ct);
}

// Durable and ordered per customer: one customer's points are awarded in sequence
[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16, Mode = LocalQueueMode.Durable)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<CheckoutCompleted>
{
    public async ValueTask HandleAsync(CheckoutCompleted evt, CancellationToken ct)
    {
        var account = await db.Accounts.SingleAsync(a => a.CustomerId == evt.CustomerId, ct);
        account.Award(points: (int)evt.Total, reason: $"order {evt.OrderId}");
    }
}
```

```csharp
// The publisher does not change: the handlers run in the background
await dispatcher.PublishAsync(new CheckoutCompleted(order.Id, order.CustomerId, order.Total), ct);
```

`PublishAsync` returns as soon as both deliveries are enqueued. Inside a transactional handler, durable deliveries are staged with the transaction and start only after it commits. A failing email handler never re-runs the loyalty handler: each handler on a queue is an independent consumer with its own dedupe record, retries and quarantine.

## How it works

`[LocalQueue]` on an event handler changes how that handler receives events. Handlers of the same event without the attribute still run inline.

| Mode | Where the message waits | Survives a crash | Retries and quarantine | E-commerce use |
|---|---|---|---|---|
| `LocalQueueMode.Buffered` | A bounded in-memory `Channel<T>` | No | In-memory retries only; quarantined on poison if a store is configured, logged otherwise | Enriching clickstream before export |
| `LocalQueueMode.Durable` (default) | The outbox, delivered through the durable-local transport | Yes | Full error policy, dedupe, quarantine | Order emails, loyalty points |

**Buffered** queues are fast and cheap: no serialization, no database write. A crash or a deployment loses whatever is in the queue. Use them for work you can lose or recompute.

**Durable** queues write an outbox row in the publisher's transaction, exactly as an integration event does, and the durable-local transport delivers it back to this service. The handler runs in the consumer host with the dedupe record committed alongside its effects. Use them for anything a customer would notice missing.

Durable local queues need a message store. A durable queue in a service without one fails at startup. Events delivered to a durable queue are stored, so they need a stable `[Message]` name (SNW0102) the same as integration events; buffered queues do not.

## Options

All options are set on the attribute. When several handlers name the same queue, they share it; queue-level settings (`Mode`, `MaxParallelism`, `Ordered`, `Capacity`) must agree, or startup fails naming both handlers.

| Option | Default | Effect |
|---|---|---|
| `name` (constructor) | Required | Queue name; shown in metrics, logs and `explain` |
| `Mode` | `LocalQueueMode.Durable` | `Buffered` or `Durable` |
| `MaxParallelism` | Processor count | Maximum messages (or, when ordered, keys) in flight at once |
| `Ordered` | `false` | One message per ordering key at a time, in order |
| `Capacity` | 10,000 | Maximum messages waiting in memory (buffered) or in the local prefetch buffer (durable) |

Per-handler settings use the usual attributes:

```csharp
[LocalQueue("emails", MaxParallelism = 8)]
[Timeout(Seconds = 30)]
[Retry(3)]
public sealed class SendOrderConfirmationEmail(...) : IEventHandler<CheckoutCompleted> { /* ... */ }
```

and code-based error policies apply by message type as everywhere else (see [error handling](/guide/handlers/error-handling)):

```csharp
o.Errors.For<CheckoutCompleted>()
    .On<SmtpException>().RetryWithCooldown(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10))
    .ThenSchedule(5, Backoff.Exponential(TimeSpan.FromMinutes(1)).WithJitter());
```

## Parallelism

`MaxParallelism` caps how many messages a queue runs at once in one instance. It is the knob that protects a downstream dependency: an email provider that allows 10 concurrent connections gets a queue with `MaxParallelism = 8`, not an unbounded fan-out.

- Each instance has its own limit. Four instances with `MaxParallelism = 8` run up to 32 sends.
- Each handler runs in its own DI scope, with the `Workload` caller kind and the original caller kept for audit.
- For a limit across the whole cluster, use a rate limit at admission (see [admission](/guide/hyperscale/admission)) or a circuit breaker on the dependency.

## Ordered lanes

With `Ordered = true`, the queue keeps one lane per ordering key. Messages for the same key run one at a time, in publish order; different keys run in parallel up to `MaxParallelism`.

```csharp
[Message("orders.checkout-completed", Version = 1)]
public sealed record CheckoutCompleted(
    Guid OrderId,
    [property: OrderingKey] Guid CustomerId,
    decimal Total) : IEvent;

[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<CheckoutCompleted> { /* ... */ }
```

The key comes from the same resolution order as for transports: an explicit key on the publish, `[OrderingKey]`, a global `o.Ordering` rule, or a saga correlation ID. A message with no key runs unordered. Retries keep the order: a failing message parks its key until it succeeds or the poison policy releases it. See [partitioning](/guide/messaging/partitioning) for the full model; local queues use the same keyed scheduler as the consumer host.

## Back pressure

Every local queue is bounded. What happens when it is full depends on the mode:

| Mode | When full | Effect on the publisher |
|---|---|---|
| Buffered | `PublishAsync` waits for space | The caller slows down to the queue's pace; the caller's cancellation token and deadline still apply |
| Durable | Rows accumulate in the outbox; the durable-local transport stops prefetching | None: the publisher only writes an outbox row |

A buffered queue in front of a slow dependency therefore slows down whoever publishes to it. If the publisher is an HTTP request, that request waits; if it would rather drop the work, use `TrySendAsync` patterns upstream or switch the queue to durable so the database absorbs the backlog.

Queue depth, wait time and processing time are reported per queue (see [observability](/guide/observability)). Alert on wait time, not depth: a deep queue that drains fast is fine.

## Timeouts

`[Timeout(Seconds = n)]` on the handler cancels its `CancellationToken` after `n` seconds. A timeout counts as a transient failure, so the error policy retries it. The handler must pass `ct` to everything it awaits; a handler that ignores the token keeps its slot until it finishes.

On shutdown, the host stops taking new messages and gives in-flight handlers the host's shutdown timeout to finish:

- **Durable:** unfinished messages are not settled and run again on the next start (deduplicated if they had committed).
- **Buffered:** unfinished and waiting messages are lost.

## When to use a local queue instead of Task.Run

`Task.Run` (or `_ = SendEmailAsync()`) after a request looks simpler, but it gives up everything the request had:

| Concern | `Task.Run` | Buffered local queue | Durable local queue |
|---|---|---|---|
| DI scope | The request's scope may already be disposed | Own scope per message | Own scope per message |
| Caller identity and tenant | Lost | Carried | Carried in the envelope |
| Runs only if the transaction committed | No | Yes, when published in a unit of work | Yes, staged with the transaction |
| Survives a crash or deployment | No | No | Yes |
| Retries, timeout, quarantine | Hand-written | Yes | Yes |
| Concurrency limit | None | `MaxParallelism` | `MaxParallelism` |
| Per-key order | No | Optional | Optional |
| Telemetry and trace continuity | Hand-written | Yes | Yes |
| Exceptions | Unobserved | Logged and handled by policy | Logged and handled by policy |

Use a local queue whenever work outlives the request that caused it. Use `Task.Run` only for CPU-bound work you await in the same request.

## Local queue or integration event

`[LocalQueue]` can also sit on a handler of an integration event, for example `AwardLoyaltyPoints : IEventHandler<OrderConfirmed>` in a Loyalty service that consumes `OrderConfirmed` from Kafka. The message is already durable on the transport, so `Mode` does not apply: the consumer host runs the handler on the named queue's lanes, which gives it the queue's `MaxParallelism` and `Ordered` settings, shared with any other handlers on that queue.

| Use | When |
|---|---|
| Local queue | The work belongs to this service and the event is internal (`CheckoutCompleted`) |
| Integration event | Other services, or a separately deployed part of this one, must react |

In a modular monolith, modules in one process keep separate stores and talk through durable local queues. Analyzer SNW0501 fails the build when one module calls another module's internal route directly. See [hosting](/guide/hosting).

## Failure behaviour

| Failure | Buffered | Durable |
|---|---|---|
| Handler throws a transient error | Retried per policy in memory | Retried per policy; scheduled retries go through the store |
| Retries exhausted | Quarantined if a store is configured; otherwise logged with a metric | Quarantined |
| Publisher's transaction rolls back | Nothing enqueued | Nothing staged |
| Process crashes | Queued and in-flight messages lost | Redelivered after restart; deduplicated |
| Queue full | Publisher waits | Backlog in the outbox |
| Handler ignores cancellation | Slot held until it returns | Slot held until it returns |

## Testing

The test host runs local queues for real. `ExecuteAndWaitAsync` waits until queued handlers have finished, so you do not need delays:

```csharp
[Fact]
public async Task Confirming_an_order_awards_points_and_sends_one_email()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule().AddLoyaltyModule());

    await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new CheckoutCompleted(orderId, customerId, 120m)));

    emails.Sent.Should().ContainSingle(e => e.OrderId == orderId);
    loyalty.PointsFor(customerId).Should().Be(120);
}
```

To test that a failing email does not affect loyalty points, make the email sender throw and assert that `host.Quarantined()` contains the email delivery while the points were still awarded. For a handler in isolation, call `HandleAsync` directly; the queue is not involved.

## Related

- [Events and publish strategies](/guide/handlers/events)
- [Partitioning and ordering](/guide/messaging/partitioning)
- [Error handling](/guide/handlers/error-handling)
- [In-memory and durable-local transports](/guide/transports/in-memory)
- [Durability](/guide/durability/)
- [Hosting and modular monoliths](/guide/hosting)
