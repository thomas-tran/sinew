# Error handling

When a handler throws, Sinew decides what happens next from an **error policy**: retry now, retry later through the store, pause the listener, quarantine the message for an operator, drop it on purpose, or publish a fault event. Policies are declared per message type and exception type, in code or with attributes, and apply the same way on every transport. This page lists every action, shows how they combine, and explains what happens inline versus through the durable store, on ordered routes, and in tests.

## Quick start

The payment gateway sometimes fails with a network error, sometimes throttles, and sometimes rejects a malformed request:

```csharp
builder.Services.AddSinew(o =>
{
    o.Errors.For<AuthorizePayment>()
        .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
        .On<GatewayThrottledException>().PauseListener(TimeSpan.FromSeconds(30))
        .On<ContractException>().Quarantine()
        .OnExhausted().PublishFault();
});
```

Reading it top to bottom:

- A network error is retried twice immediately, then up to five more times with exponential backoff (about 1, 2, 4, 8 and 16 seconds, jittered).
- A throttling response pauses the whole `payments` listener for 30 seconds.
- A contract error will never succeed, so it goes straight to quarantine.
- When retries run out, a `Fault<AuthorizePayment>` event is published so the checkout saga can compensate, and the message is quarantined.

The handler itself contains no retry code and no `try`/`catch`.

## How it works

1. The handler (or a hook, or the commit) throws.
2. The unit of work rolls back, including the dedupe record, so the next attempt starts clean.
3. Exception actions and exception handlers run (see [middleware](/guide/handlers/middleware#exception-handlers-and-actions)). If an exception handler returns a fallback, the attempt counts as a success and stops here.
4. The error policy finds the first `.On<TException>()` rule that matches, in declaration order, and runs its next unused action.
5. When the rule's actions are used up, the `OnExhausted()` actions run. The default is `Quarantine()`.

`IMessageContext.Attempt` tells the handler which attempt it is on. The attempt count travels with the message, so it survives scheduled retries and restarts.

### Which failures skip the policy

Some failures are permanent by nature. They go straight to quarantine with a reason code, on attempt 1, whatever the policy says:

| Reason | Cause |
|---|---|
| `UnknownContract` | Message name or version not in this service's manifest |
| `InvalidPayload` | Deserialization failed, or size or depth limit exceeded |
| `Invalid` | Validation failed, or a before hook returned `HookResult.Invalid` |
| `NotFound` | A before hook returned `HookResult.NotFound` |
| `Forbidden` | Consumer access check or `HookResult.Forbidden` |
| `IdConflict` | Same message ID seen with a different payload |
| `Expired` | `[Expires]` passed before the message was handled |

### Default policies

| Route | Default |
|---|---|
| Local dispatch (`SendAsync`, `PublishAsync` of `IEvent`) | No retry. The exception reaches the caller |
| Message routes (consumer host, durable local queues, scheduled and recurring messages) | `ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())`, then `Quarantine()` |

Override the message-route default for the whole service with `o.Errors.ForAll()`:

```csharp
o.Errors.ForAll()
    .On<NpgsqlException>(ex => ex.IsTransient).RetryInline(1).ThenSchedule(10, Backoff.Exponential(TimeSpan.FromSeconds(2)).WithJitter())
    .On<Exception>().ThenSchedule(3, Backoff.Fixed(TimeSpan.FromSeconds(30)));
```

Precedence: a rule for the message type wins over a rule for the listener, which wins over `ForAll()`. Within one level, the first matching `.On<>()` wins, so put specific exceptions before general ones.

## Error actions

| Action | Effect | Holds the message? |
|---|---|---|
| `RetryInline(n)` | Retry immediately, up to `n` times | Yes |
| `RetryWithCooldown(params TimeSpan[])` | Retry after each listed delay | Yes |
| `ThenSchedule(n, backoff)` | Release the message; retry up to `n` times through the store | No |
| `PauseListener(duration)` | Stop the route's listener; the message is retried after the pause | No |
| `Quarantine()` | Park the message for an operator | No |
| `Discard()` | Drop the message on purpose; audited | No |
| `PublishFault()` | Publish `Fault<TMessage>`; combine with a terminal action | No |
| `Custom<TAction>()` | Run your own continuation | Your choice |
| `OnExhausted()` | Starts the list of actions to run when retries are used up | n/a |

Listener-wide circuit breakers are configured separately with `o.Errors.Listener(...)`; see [circuit breakers](#circuit-breakers).

### RetryInline

```csharp
o.Errors.For<ReserveStockForPreorder>()
    .On<DbUpdateConcurrencyException>().RetryInline(3);
```

Runs the handler again straight away, in a fresh DI scope and a fresh transaction. Use it for failures that clear in milliseconds: optimistic concurrency conflicts, deadlock victims, a dropped connection.

### RetryWithCooldown

```csharp
o.Errors.For<IndexProduct>()
    .On<SearchUnavailableException>().RetryWithCooldown(
        TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
```

Retries after each delay while still holding the message. The total of the delays plus handler time must stay well under the transport's lock or poll limit: 5 minutes for Service Bus peek-lock and Kafka's `max.poll.interval.ms` by default, 30 seconds (renewable) for Kafka share-group record locks. Keep cooldowns to a few seconds; use `ThenSchedule` for anything longer.

### ThenSchedule and backoff

```csharp
o.Errors.For<AuthorizePayment>()
    .On<HttpRequestException>().ThenSchedule(6, Backoff.Exponential(TimeSpan.FromSeconds(2)).WithJitter().WithMaxDelay(TimeSpan.FromMinutes(2)));
```

Settles the message with the broker and writes a retry row with a due time to the store (outbox `due_at`), in the same transaction as the attempt record. When it is due, the relay delivers it again. The consumer is free to work on other messages meanwhile, and nothing is lost if the host restarts. When the transport supports native delayed delivery, it is used for the final hop.

| Backoff | Delays for attempts 1, 2, 3, 4 |
|---|---|
| `Backoff.Fixed(TimeSpan.FromSeconds(10))` | 10 s, 10 s, 10 s, 10 s |
| `Backoff.Linear(TimeSpan.FromSeconds(5))` | 5 s, 10 s, 15 s, 20 s |
| `Backoff.Exponential(TimeSpan.FromSeconds(1))` | 1 s, 2 s, 4 s, 8 s |

Modifiers:

- `.WithJitter()` randomizes each delay between 50% and 100% of its computed value. Use it whenever many messages can fail at once (a gateway outage during a sale); without it, every retry arrives at the same moment and causes a second outage.
- `.WithMaxDelay(TimeSpan)` caps any single delay. Default cap: 15 minutes.

### Chaining

Actions in one rule run in sequence. This rule allows 1 + 2 + 5 = 8 attempts in total:

```csharp
.On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
```

### PauseListener

```csharp
o.Errors.For<AuthorizePayment>()
    .On<GatewayThrottledException>().PauseListener(TimeSpan.FromSeconds(30));
```

Stops the listener that received the message: no new messages are taken for the duration, in-flight messages finish, and the failing message is released and retried after the pause. Use it when every message on the listener will fail for the same reason, such as a throttled payment gateway. A paused listener counts the attempt, and pauses show as a listener-state metric.

### Quarantine and Discard

```csharp
o.Errors.For<PaymentWebhook>()
    .On<UnknownPaymentException>().Quarantine()
    .On<DuplicateWebhookException>().Discard();
```

`Quarantine()` stores the message with its headers, the last exception, the attempt count and a failure fingerprint (exception type plus top frame), and settles it with the broker. Operators browse, replay or discard it; see [quarantine](/guide/durability/quarantine).

`Discard()` drops the message. It is always logged with the reason and counted, and the drop is written to the audit log. Use it only when losing the message is genuinely correct.

### PublishFault

```csharp
o.Errors.For<AuthorizePayment>()
    .OnExhausted().PublishFault();
```

Publishes `Fault<AuthorizePayment>`, an integration event carrying the original message, its ID, the exception type and message, the attempt count and the time. It is published durably, in the same transaction that quarantines the message. The terminal action still runs: add `.Discard()` after `PublishFault()` if the fault is the only record you want.

The checkout saga uses it to compensate instead of waiting for its 15-minute timeout:

```csharp
public void Handle(Fault<AuthorizePayment> fault) => Compensate("PaymentFailed");
```

Fault events are named after the original message with a `.fault` suffix (`payments.authorize-payment.fault`) and routed by the same patterns.

### Custom actions

Implement `IErrorAction` when the built-in actions do not fit. A common case is honouring a provider's `Retry-After`:

```csharp
public sealed class RetryAfterFromProvider : IErrorAction
{
    public ValueTask<ErrorDecision> DecideAsync(ErrorContext context, CancellationToken ct) =>
        ValueTask.FromResult(context.Exception is ProviderRateLimitedException { RetryAfter: { } delay } && context.Attempt < 10
            ? ErrorDecision.RetryAfter(delay)          // scheduled through the store
            : ErrorDecision.Quarantine("RateLimitedTooLong"));
}

o.Errors.For<SyncProductToMarketplace>()
    .On<ProviderRateLimitedException>().Custom<RetryAfterFromProvider>();
```

`ErrorContext` gives the message, exception, attempt, route and `IMessageContext`. `ErrorDecision` is one of `RetryInline()`, `RetryAfter(TimeSpan)`, `Quarantine(reason)` or `Discard(reason)`.

## Attribute forms

For simple cases, put the policy on the message or the handler:

```csharp
[Retry(3)]
[Timeout(Seconds = 30)]
public sealed class SendConfirmationEmail(IEmailSender email, IMessageContext message) : IEventHandler<OrderConfirmed>
{
    public ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct) =>
        email.SendOrderConfirmedAsync(evt.OrderId, idempotencyKey: message.IdempotencyKey, ct);
}
```

| Attribute | Equivalent |
|---|---|
| `[Retry(n)]` on a message route | `.On<Exception>().ThenSchedule(n, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())` |
| `[Retry(n)]` on a local route | `.On<Exception>().RetryInline(n)` |
| `[Timeout(Seconds = s)]` | Cancels the handler's token after `s` seconds; see [timeouts](#timeouts) |
| `[Expires(Seconds = s)]` on a message | Quarantine as `Expired` if not handled within `s` seconds of staging |

An attribute on the handler applies to that handler only, which matters for integration events with several handlers. Code configuration for the same message type replaces the attribute, and `explain` shows which one is in effect.

## Inline versus durable

| | Local dispatch | Message route |
|---|---|---|
| Who sees the exception | The caller of `SendAsync` | The consumer host |
| Actions available | `RetryInline`, `RetryWithCooldown`, `Custom` | All |
| Attempt state | In memory, for this call only | In the envelope and store; survives restarts |
| Transaction per attempt | Yes, a fresh unit of work each time | Yes, including the dedupe record |
| Configuring `ThenSchedule`, `PauseListener`, `Quarantine`, `Discard` or `PublishFault` | Startup error naming the route | Allowed |

Inline retries on a local route delay the caller. A shopper waiting on `POST /orders` waits through every retry, so keep inline retries for local routes to one or two.

### Inline versus scheduled on message routes

- **Inline** (`RetryInline`, `RetryWithCooldown`) keeps the lock or lease and the consumer slot. Fast, but a long cooldown blocks capacity and risks losing the lock, which causes a redelivery and a duplicate attempt (harmless, because dedupe still holds, but wasteful).
- **Scheduled** (`ThenSchedule`) gives the slot back and costs a store write per retry. Use it for anything that needs more than a few seconds to clear.

The lifecycle states are shown in the [message lifecycle diagram](/diagrams/04-message-lifecycle.html): Delivered → Retry scheduled → Ready → Delivered, and finally Processed or Quarantined.

## Timeouts

```csharp
[Message("shipping.book-courier", Version = 1)]
[Timeout(Seconds = 20)]
public sealed record BookCourier(Guid OrderId, string Carrier) : ICommand;
```

`[Timeout]` on a message or handler cancels the handler's `CancellationToken` when the time is up.

- On a **message route**, a timeout is a transient failure: the transaction rolls back and the error policy applies, as for any exception. Match it with `.On<HandlerTimeoutException>()`.
- On a **local route**, the caller receives `HandlerTimeoutException`.
- With no `[Timeout]`, message handlers use `Consumers:DefaultTimeout` (none by default), and local handlers are bounded by the caller's token and deadline.

A timeout only cancels the token. A handler that ignores it keeps running; on a consumer, the lease may then expire and the message be redelivered. Pass `ct` to every call.

For outbound HTTP calls, put timeouts and retries on the `HttpClient` with `Microsoft.Extensions.Http.Resilience`, so a slow carrier API fails fast inside one attempt. Remember that retries multiply: three HTTP retries inside each of eight message attempts is 24 calls to the carrier.

## Circuit breakers

A circuit breaker pauses a listener when too many of its messages fail, and resumes it carefully:

```csharp
o.Errors.Listener("payments").CircuitBreaker(
    failureRatio: 0.5,                     // open when half of recent messages fail
    minimumThroughput: 50,                 // ...out of at least 50 in the sampling window
    breakFor: TimeSpan.FromMinutes(1));    // stay open for a minute
```

| State | Behaviour |
|---|---|
| Closed | Normal processing; failures counted over a 30-second sampling window |
| Open | Listener paused; in-flight messages finish; nothing new is taken for `breakFor` |
| Half-open | One message is processed as a probe. Success closes the circuit; failure reopens it |

The listener name is the receiving endpoint (queue, subscription or local queue) shown by `explain`. Only failures that reach the error policy count; permanent failures such as `Invalid` do not trip the breaker. Circuit state is exported as a metric; alert on it.

During a payment gateway outage at peak, the breaker stops thousands of doomed attempts per minute. Orders wait in `Stock reserved`, and the checkout saga compensates when its timeout fires.

## Poison policy for ordered routes

On an ordered route, a failing message parks its key: later messages for the same `OrderId` wait behind it, while other orders carry on. Every retry action preserves this order, because the key stays parked until the message succeeds or leaves. See [partitioning](/guide/messaging/partitioning) and [diagram 7](/diagrams/07-partitioned-sequential-processing.html).

When retries run out, the route's poison policy decides what happens to the key:

| Policy | Effect | Use when |
|---|---|---|
| `OnPoison.ParkKey` (default) | The message is quarantined and the key stays blocked; an alert fires. Replaying or discarding the message from quarantine releases the key | Later messages are meaningless without this one (order lifecycle) |
| `OnPoison.SkipAndContinue` | The message is quarantined and the key is released | Each message stands alone (stock level snapshots) |

```csharp
o.Route("orders.*").To("events").Ordered();                                    // ParkKey
o.Route("inventory.*").To("events").Ordered().OnPoison(OnPoison.SkipAndContinue);
```

Analyzer SNW0302 fails the build when an ordered route uses an error action that moves the message behind later ones for the same key without parking it (a requeue to the back of the broker queue, for example from a custom action). Replace it with `ThenSchedule`.

## Failure behaviour

| Situation | Result |
|---|---|
| Host crashes during an inline retry | The broker redelivers; the attempt count from the envelope continues |
| Store unavailable when scheduling a retry | The message is not settled; the broker redelivers it after the lock expires |
| `PublishFault` with no subscribers | The fault is delivered to the transport and ignored |
| Exception thrown by a custom action | Treated as `Quarantine("ErrorActionFailed")` |
| Retries exhausted with no `OnExhausted()` | `Quarantine()` |

## Testing

The test host runs the real error policies on controlled time, so scheduled retries fire when you advance the clock:

```csharp
[Fact]
public async Task Gateway_outage_retries_then_publishes_a_fault()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddPaymentsModule();
        s.AddSingleton<IPaymentGateway>(new AlwaysFailingGateway(new HttpRequestException("connection reset")));
    });

    await host.DeliverAsync(new AuthorizePayment(orderId, 120.50m));
    host.Time.Advance(TimeSpan.FromMinutes(5));          // fires every scheduled retry

    host.Published<Fault<AuthorizePayment>>().Should().ContainSingle(f => f.Message.OrderId == orderId && f.Attempts == 8);
    host.Quarantined().Should().ContainSingle();
}

[Fact]
public async Task Contract_errors_are_quarantined_on_the_first_attempt()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddPaymentsModule();
        s.AddSingleton<IPaymentGateway>(new AlwaysFailingGateway(new ContractException("currency missing")));
    });

    await host.DeliverAsync(new AuthorizePayment(orderId, 120.50m));

    host.Quarantined().Should().ContainSingle(q => q.Attempts == 1);
    host.Published<Fault<AuthorizePayment>>().Should().BeEmpty();
}
```

To test the saga's reaction, deliver the fault directly: `await host.DeliverAsync(new Fault<AuthorizePayment>(...))`, then assert `host.Sent<ReleaseStock>()`.

## Related

- [Middleware: exception handlers and actions](/guide/handlers/middleware)
- [Quarantine](/guide/durability/quarantine)
- [Partitioning and ordered routes](/guide/messaging/partitioning)
- [Sagas](/guide/sagas)
- [Consumer host design](/design/consumer-host)
- [Observability](/guide/observability)
