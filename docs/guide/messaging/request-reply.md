# Request/reply

`RequestAsync` sends a command to another service over a broker and waits for the reply. It exists so that code written against Wolverine's remote `InvokeAsync` or MassTransit's request client can move to Sinew without a redesign. It is **not durable and not recommended** for new code: prefer an HTTP or gRPC call when you need an answer now, and a [saga](/guide/sagas) or an integration event when you do not.

## Quick start

The Storefront asks Shipping for a delivery quote while the shopper is on the checkout page.

```csharp
// Contracts
[Message("shipping.quote-delivery", Version = 1)]
[Access(Policy = "Shipping.Quote", Callers = CallerKinds.Workload)]   // optional on transport routes (implicit Workload-only access); explicit here for the policy
public sealed record QuoteDelivery(Guid CartId, Address ShipTo, decimal Weight) : ICommand<DeliveryQuote>;

public sealed record DeliveryQuote(decimal Price, DateOnly EstimatedDelivery);
```

```csharp
// Storefront: route the request, then call RequestAsync
o.Route("shipping.*").To("commands");

public sealed class CheckoutQuotes(IDispatcher dispatcher)
{
    public async ValueTask<DeliveryQuote?> GetQuoteAsync(Guid cartId, Address shipTo, decimal weight, CancellationToken ct)
    {
        try
        {
            return await dispatcher.RequestAsync(new QuoteDelivery(cartId, shipTo, weight), TimeSpan.FromSeconds(3), ct);
        }
        catch (TimeoutException)
        {
            return null;   // show "delivery price calculated at the next step"
        }
    }
}
```

```csharp
// Shipping: an ordinary command handler; its return value is the reply
public sealed class QuoteDeliveryHandler(IRateCard rates) : ICommandHandler<QuoteDelivery, DeliveryQuote>
{
    public async ValueTask<DeliveryQuote> HandleAsync(QuoteDelivery cmd, CancellationToken ct) =>
        await rates.QuoteAsync(cmd.ShipTo, cmd.Weight, ct);
}
```

## How it works

1. Each instance that calls `RequestAsync` creates one non-durable **reply queue** at startup (an auto-delete Service Bus queue, an exclusive RabbitMQ queue, or the transport's equivalent).
2. `RequestAsync` sends the command **directly** to the route's destination, with a `replyto` address and an expiry equal to the timeout. It does not go through the outbox.
3. The receiving service's consumer host runs the handler and sends the return value to the reply address.
4. The caller matches the reply by message ID and completes the `ValueTask`, or throws `TimeoutException` when the timeout passes.

The effective timeout is the shorter of the `timeout` argument and the caller's remaining deadline.

## Why it is discouraged

| Problem | Consequence |
|---|---|
| **Not durable.** The request is not staged in the outbox | A crash or broker outage loses the request; the caller sees a timeout |
| **Not atomic.** The request is sent immediately, even inside a transaction | If your transaction rolls back, the other service may already have acted |
| **Timeouts are ambiguous.** A timeout means "no reply in time", not "not done" | The handler may still run after the caller gave up. Any side effect it has can happen without the caller knowing |
| **Temporal coupling.** The caller is blocked on the other service | If Shipping is slow, checkout is slow; if Shipping is down, checkout degrades. A broker adds a hop without adding resilience |
| **Capacity.** Each waiting request holds a request slot and memory | Under overload, waiting requests pile up instead of being shed |

Because of the timeout ambiguity, only use `RequestAsync` for commands that are safe to run without the caller seeing the result: quotes, lookups, validations. Never use it for "charge the card" or "reserve the stock".

## What to use instead

| You need | Use |
|---|---|
| An answer now, from a service you own | HTTP or gRPC with a resilience pipeline (timeouts, retries, circuit breaker) |
| An answer now, read-only, and the data changes slowly | A local read model kept up to date from integration events |
| Another service to do something, and to know when it is done | Send a remote command; the receiver publishes an event; a [saga](/guide/sagas) or handler reacts |
| A multi-step process with replies and compensation | A [saga](/guide/sagas) |
| A process that waits days or for a human | A [workflow engine](/guide/workflows) |

For example, checkout does not ask Payments "is this authorized?". It sends `AuthorizePayment` and the checkout saga reacts to `PaymentAuthorized` or `PaymentDeclined`, both of which are durable.

## Saga replies

A saga can reply to the sender of the message it is handling with `Reply(...)`. The reply is staged in the outbox with the saga's state, so unlike `RequestAsync` it is atomic with the saga's decision.

```csharp
[Message("orders.get-checkout-status", Version = 1)]
public sealed record GetCheckoutStatus(Guid OrderId) : ICommand<CheckoutStatus>;

public sealed record CheckoutStatus(Guid OrderId, string Stage, string? CancelReason);

[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00", StartedBy = typeof(OrderPlaced))]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    // ... other handlers ...

    public void Handle(GetCheckoutStatus q) =>
        Reply(new CheckoutStatus(State.OrderId, State.Stage, State.CancelReason));
}
```

Where the reply goes:

- If the incoming message carries a reply address (it was sent with `RequestAsync`), the reply goes there. The requester receives it if it is still waiting.
- If it carries none, the reply is routed by its own `[Message]` name like any outgoing message. Give the reply type a name and a route if you rely on this.

Saga handlers are synchronous and do no I/O, so a saga reply never waits on anything. The requester's timeout still applies on its side.

## Timeouts

| Setting | Where | Default |
|---|---|---|
| `timeout` argument | Each `RequestAsync` call | Required |
| Caller deadline | From the entry adapter (for example the HTTP request's deadline) | Applies when shorter |
| Request expiry | Set to the timeout on the outgoing envelope | The receiver drops requests that expired before it started them |

Choose a timeout shorter than your caller's own budget, with room to fall back. In the quick start, three seconds leaves the checkout page time to render without a quote.

Requests that expire before the receiver starts them are **dropped with a metric**, not quarantined: the requester has already given up, and quarantining every late request during an outage would flood the quarantine with messages nobody can act on. This is the one place where an expired message is not quarantined.

## Failure behaviour

| Failure | Caller sees | Receiver does |
|---|---|---|
| Receiver slow, reply after the timeout | `TimeoutException` | Runs the handler; the late reply is discarded |
| Receiver down | `TimeoutException` | Nothing, or processes the request on recovery if it has not expired |
| Broker down | `TimeoutException` or a transport exception | Nothing |
| Handler throws | `DispatchException` with the failure kind and problem details from the reply | Error policy does **not** retry requests; the failure is returned |
| Access denied | `DispatchException` with `FailureKind.Denied` | Nothing |
| Caller instance restarts while waiting | The call is lost with the process | Reply sent to a reply queue that no longer exists |

## Limits

- Requests and replies are limited by the transport's message size; claim check is not used for them.
- `RequestAsync` needs a transport that supports non-durable per-instance queues. Startup reports transports that do not.
- Each in-flight request holds memory until it completes or times out. Admission control limits them like any other outbound work.

## Testing

The test host routes requests over the in-memory transport and runs the receiving handler if it is registered:

```csharp
[Fact]
public async Task Quote_falls_back_when_shipping_does_not_answer()
{
    await using var host = await TestHost.StartAsync(s => s.AddStorefrontModule());
    host.StubTransport("commands");   // no Shipping handler: requests are recorded, never answered

    var quote = await host.Services.GetRequiredService<CheckoutQuotes>()
                     .GetQuoteAsync(cartId, shipTo, 2.5m, CancellationToken.None);

    quote.Should().BeNull();
    host.Sent<QuoteDelivery>().Should().ContainSingle();
}
```

Timeouts use the host's fake clock, so the test does not wait three real seconds. For saga replies, deliver the query to the saga with `host.DeliverAsync` and assert on `host.Sent<CheckoutStatus>()`.

## Related

- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Sagas](/guide/sagas)
- [HTTP bindings](/guide/http)
- [Migrating from Wolverine, MassTransit and NServiceBus](/introduction/from-wolverine)
- [Admission and overload](/guide/hyperscale/admission)
