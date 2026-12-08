---
title: "Testing"
description: "Testing handlers and pipelines with Sinew.Testing."
type: guide
area: testing
verified: af13b92
---

# Testing

::: warning Status: not yet verified
This page has not yet been verified against `src/Sinew.Testing`. `TestHost`, `FakeDispatcher`, `TestCaller` and `MessageLog` exist; members such as `DeliverAsync`, `Quarantined()` and `Scheduled<T>()` are not built. The code samples on this page are not compiled.
:::


`Sinew.Testing` gives you a test host that runs the real pipeline (admission, access, validation, behaviors, unit of work, sagas) on an in-memory transport and store, records every message it publishes, sends and schedules, and lets you control time. For handlers tested in isolation there is `FakeDispatcher`. Adapter authors get a conformance kit. This page covers all three, plus how the framework itself is tested with deterministic simulation.

The examples use xUnit; the library does not depend on a test framework or an assertion library.

## Quick start

```csharp
public sealed class PlaceOrderTests
{
    [Fact]
    public async Task Placing_an_order_publishes_OrderPlaced()
    {
        await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
        var cartId = await host.SeedCartAsync(customerId, ("SKU-123", 2));     // your own test helper

        var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

        var placed = Assert.Single(host.Published<OrderPlaced>());
        Assert.Equal(receipt.OrderId, placed.OrderId);
    }
}
```

`AddOrdersModule()` is generated for each module, so the test registers exactly what production registers. Replace individual services (a payment gateway client, a clock) with normal DI overrides inside the lambda.

## The test host

| Member | What it does |
|---|---|
| `TestHost.StartAsync(services, configure?)` | Builds the host with the in-memory store and transport. `configure` receives the same options as `AddSinew` |
| `SendAsync(message, caller:)` | Dispatches like `IDispatcher.SendAsync`, as the given caller. Default caller: `TestCaller.System("test")` |
| `ExecuteAndWaitAsync(action)` | Runs `action` and returns once every message it caused, local or in-memory, has been handled |
| `DeliverAsync(message)` | Delivers a message as if it arrived from a transport (caller kind `Workload`) |
| `Published<T>()`, `Sent<T>()`, `Scheduled<T>()` | Messages the host recorded, in order |
| `Quarantined()` | Quarantined messages with their reason code |
| `Time` | A fake `TimeProvider` (`Microsoft.Extensions.Time.Testing.FakeTimeProvider`) |
| `StubTransport(name)` | Replaces one named transport with a recording stub |
| `Services` | The host's `IServiceProvider`, for arranging data |

The host is cheap to start (no network), so use one per test. It runs the generated pipeline, which means a missing `[Access]`, a failing validator or a misordered behavior fails your test the same way it would fail production.

## Tracked activity

Most business flows cascade: `PlaceOrder` publishes `OrderPlaced`, a local handler awards loyalty points, a saga sends `AuthorizePayment`. `ExecuteAndWaitAsync` waits for the whole cascade inside the host:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule().AddInventoryModule());
host.StubTransport("commands");                     // payments leave the service

await host.ExecuteAndWaitAsync(() =>
    host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId)).AsTask());

Assert.Single(host.Published<OrderPlaced>());       // Orders
Assert.Single(host.Published<StockReserved>());     // Inventory's ReserveStock handler ran
Assert.Single(host.Sent<AuthorizePayment>());       // the checkout saga reacted
```

It times out after 30 seconds by default (`timeout:` parameter) and fails with the list of messages still in flight, which is usually enough to see where a flow stalls. Messages routed to a stubbed transport count as handled when they are sent.

## Controlled time

Scheduled messages, recurring messages, saga timeouts, idempotency windows, rate-limit buckets and deadlines all use `TimeProvider`. Advance it instead of sleeping:

```csharp
await host.SendAsync(new AddToCart(cartId, "SKU-123", 1), caller: TestCaller.User(customerId));
Assert.Single(host.Scheduled<SendCartReminder>());

await host.ExecuteAndWaitAsync(() => { host.Time.Advance(TimeSpan.FromHours(1)); return Task.CompletedTask; });

Assert.Single(host.Sent<SendCartReminder>());
```

## Stub transports

Keep the in-memory transport for your own routes and stub the ones that leave the service:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
var payments = host.StubTransport("commands");       // Service Bus in production

await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new StockReserved(orderId)).AsTask());

var authorize = Assert.Single(payments.Sent<AuthorizePayment>());
Assert.Equal(59.90m, authorize.Amount);
```

`payments.FailWith(new TransportUnavailableException())` makes the next send fail, so you can test that rows stay in the outbox and are retried.

## Testing sagas

Drive a saga by delivering the messages it handles, in the order you want to test, and assert on what it sends and publishes. Delivery uses the real saga store and optimistic concurrency.

```csharp
[Fact]
public async Task Declined_payment_releases_stock_and_cancels_the_order()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

    await host.DeliverAsync(new StockReserved(receipt.OrderId));
    await host.DeliverAsync(new PaymentDeclined(receipt.OrderId, "InsufficientFunds"));
    Assert.Single(host.Sent<ReleaseStock>(), c => c.OrderId == receipt.OrderId);

    await host.DeliverAsync(new StockReleased(receipt.OrderId));
    var cancelled = Assert.Single(host.Published<OrderCancelled>());
    Assert.Equal("PaymentDeclined", cancelled.Reason);
}

[Fact]
public async Task Late_authorization_after_timeout_is_voided()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());
    var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));
    await host.DeliverAsync(new StockReserved(receipt.OrderId));

    await host.ExecuteAndWaitAsync(() => { host.Time.Advance(TimeSpan.FromMinutes(16)); return Task.CompletedTask; });
    await host.DeliverAsync(new PaymentAuthorized(receipt.OrderId, authorizationId));

    Assert.Single(host.Sent<VoidPayment>());
    Assert.Empty(host.Published<OrderConfirmed>());
}
```

`host.Saga<CheckoutState>(orderId)` returns the current state (or `null` once the tombstone has expired) when you want to assert on it directly. Because saga handlers are synchronous and do no I/O, you can also unit test them without a host; see [sagas](/guide/sagas).

## Testing access and tenants

Every protected route deserves an allow test and a deny test. `TestCaller` builds callers of each kind:

```csharp
TestCaller.User(customerId)
TestCaller.Agent(supportBotId, actingFor: customerId)
TestCaller.System("nightly-repricing")
TestCaller.Tenant("seller-42")              // a user caller in tenant seller-42
```

Cross-tenant leakage is the test to never skip in a multi-tenant service:

```csharp
var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.Tenant("seller-42"));

var ex = await Assert.ThrowsAsync<DispatchException>(() =>
    host.SendAsync(new GetOrderStatus(receipt.OrderId), caller: TestCaller.Tenant("seller-7")).AsTask());
Assert.Equal(FailureKind.NotFound, ex.Failure);
```

The test host's in-memory tenant catalog accepts any tenant you use. Register specific tenant models or suspended tenants with `configure: o => o.Tenancy(...)` when you test tenant resolution.

## Quarantine and failure paths

```csharp
await host.DeliverAsync(new OrderPlaced(orderId, customerId, Lines: [], Total: 0m));   // fails validation

var q = Assert.Single(host.Quarantined());
Assert.Equal("Invalid", q.Reason);
```

To test retries, make a dependency throw and advance time past each backoff; `host.Quarantined()` shows the message once retries are exhausted.

## Unit tests with FakeDispatcher

For a handler tested on its own, inject `FakeDispatcher`. It records instead of dispatching:

```csharp
[Fact]
public async Task Reserving_stock_publishes_StockReserved()
{
    var dispatcher = new FakeDispatcher();
    var handler = new ReserveStock(inventoryDb, new FakeUnitOfWork(), dispatcher);

    await handler.HandleAsync(new OrderPlaced(orderId, customerId, lines, 59.90m), CancellationToken.None);

    Assert.Single(dispatcher.Published.OfType<StockReserved>());
}
```

Configure results for sends with `dispatcher.Returns<GetProduct, ProductDto>(q => new ProductDto(q.Sku, "Kettle", 49m))`. Handlers written as [pure handlers](/guide/handlers/) that return `Handled<TResult>` need no fake at all: assert on the returned value.

## Running against real infrastructure

The test host can use a real store or transport, which is useful with Testcontainers for one or two integration tests per service:

```csharp
await using var host = await TestHost.StartAsync(
    s => s.AddOrdersModule(),
    o => o.UsePostgreSql(connectionString: postgres.GetConnectionString()));
```

Keep most tests in memory; they run in milliseconds and cover the same pipeline.

## Conformance kit for adapter authors

A transport or store adapter is "pluggable" only if it passes the conformance kit in `Sinew.Testing.Conformance`. Derive from the suite and supply the adapter:

```csharp
public sealed class NatsTransportConformance : TransportConformanceSuite
{
    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct) =>
        ValueTask.FromResult<ITransport>(new NatsTransport("events", NatsTestServer.Url));

    public static IEnumerable<object[]> Cases => AllCases();

    [Theory, MemberData(nameof(Cases))]
    public Task Conforms(ConformanceCase testCase) => RunAsync(testCase);
}
```

Cases run only when the adapter's `TransportCapabilities` advertise the feature (ordering cases need per-key ordering, lease cases need lease renewal). The suite covers:

- happy path, batch send and batch consume;
- kill the relay after send; kill the consumer after commit; expire leases;
- duplicate messages and concurrent duplicate API commands;
- ordering per key under key-parallel consumption;
- lock renewal on long handlers;
- hostile ingress: oversized, deeply nested, unknown type, forged tenant;
- replay and redrive authorization.

`StoreConformanceSuite` does the same for stores, including cross-tenant leakage tests for every store interface. See the [transport SPI](/design/transport-spi).

## Deterministic simulation

The framework's core state machines (relay lease and fence, offset watermark with completed-offset sets, saga transitions, keyed lanes and parking) are tested with a seeded simulator. It runs many virtual nodes in one process, injects crashes, delays, duplicate deliveries and reordering, and checks invariants after every step: no committed message lost, no effect applied twice, no saga in two states.

A failing run prints its seed, and replaying that seed reproduces the exact interleaving. Adapter authors can run the conformance kit under the simulator's fault injection by setting `SINEW_SIMULATION_SEED`. Details are in the [testing strategy](/design/testing-strategy).

## Related

- [Sagas](/guide/sagas)
- [Access policy](/guide/security/access)
- [In-memory transport](/guide/transports/in-memory)
- [Transport SPI](/design/transport-spi)
- [Testing strategy](/design/testing-strategy)
