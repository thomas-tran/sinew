# Getting started

This walk-through builds a small shop service from an empty folder: a product query, an order command exposed over HTTP, an integration event on Kafka, a payment command on Azure Service Bus, local infrastructure through Aspire, and a test. It takes about 30 minutes, and you write no registration code.

::: info Status
Stage 1 of the design is implemented: the dispatcher, pipeline, source generator and `Sinew.Testing`. The walk-through below goes further: HTTP, Kafka, Azure Service Bus, the outbox and Aspire are designed but not built, and package names for them are design targets. For what runs today, read [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md) and the sample in `samples/GettingStarted`. In stage 1 you call `AddSinew()` and one generated `Add{Name}Module()` per project; the "no registration code" claim below is the target, not the current state.
:::

## What you will build

| Piece | Kind | How it is reached |
|---|---|---|
| `GetProduct` | Query | `GET /products/{sku}` |
| `PlaceOrder` | Transactional, idempotent command | `POST /orders` |
| `OrderPlaced` | Integration event, keyed by `OrderId` | Kafka, through the outbox |
| `AuthorizePayment` | Remote command | Azure Service Bus queue `payments`, through the outbox |

The [request transaction diagram](/diagrams/02a-request-transaction-sequence.html) shows what happens inside `POST /orders` once you are done.

## Prerequisites

- .NET 10 SDK or later. Everything here also works on .NET 11; see [target frameworks](/introduction/target-frameworks).
- Docker or Podman, for the containers Aspire starts (PostgreSQL, Kafka, the Service Bus emulator).
- The Aspire project templates: `dotnet new install Aspire.ProjectTemplates`.

## 1. Create the solution

```bash
mkdir Shop && cd Shop
dotnet new sln -n Shop
dotnet new web                    -n Shop.Api             -o src/Shop.Api
dotnet new aspire-apphost         -n Shop.AppHost         -o src/Shop.AppHost
dotnet new aspire-servicedefaults -n Shop.ServiceDefaults -o src/Shop.ServiceDefaults
dotnet new xunit                  -n Shop.Tests           -o tests/Shop.Tests

dotnet sln add src/Shop.Api src/Shop.AppHost src/Shop.ServiceDefaults tests/Shop.Tests
dotnet add src/Shop.Api      reference src/Shop.ServiceDefaults
dotnet add src/Shop.AppHost  reference src/Shop.Api
dotnet add tests/Shop.Tests  reference src/Shop.Api
```

## 2. Add the packages

```bash
cd src/Shop.Api
dotnet add package Sinew                            # dispatcher, generator, analyzers
dotnet add package Sinew.AspNetCore                 # MapQuery, MapCommand, ProblemDetails
dotnet add package Sinew.Messaging                  # outbox, relay, consumer host
dotnet add package Sinew.Store.EntityFrameworkCore  # unit of work over your DbContext
dotnet add package Sinew.Transport.InMemory         # first run, no broker
dotnet add package Aspire.Npgsql.EntityFrameworkCore.PostgreSQL
dotnet add package Microsoft.AspNetCore.Authentication.JwtBearer
cd ../..
```

`Sinew` contains the source generator. It runs during build, finds your handlers, writes the code that calls them and registers them in DI. There is no assembly scanning at runtime, so the service stays Native AOT and trimming compatible.

## 3. Add the data model

The shop keeps products, carts and orders in one PostgreSQL database. The framework's own tables (outbox, idempotency receipts, inbox) live in the same database, so an order and its outgoing messages commit in one transaction.

```csharp
// src/Shop.Api/Data/ShopDb.cs
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Cart> Carts => Set<Cart>();
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.AddSinewTables();     // outbox, receipts, inbox, quarantine
        model.Entity<Product>().HasKey(p => p.Sku);
        model.Entity<Order>().OwnsOne(o => o.ShipTo);
        model.Entity<Order>().OwnsMany(o => o.Lines, l => l.ToJson());
    }
}

public sealed class Product
{
    public required string Sku { get; set; }
    public required string Name { get; set; }
    public decimal Price { get; set; }
}

public sealed class Cart
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public List<CartLine> Lines { get; set; } = [];
}

public sealed class CartLine
{
    public int Id { get; set; }
    public required string Sku { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public sealed class Order
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public required Address ShipTo { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
    public decimal Total { get; set; }
    public DateTimeOffset PlacedAt { get; set; }
}

public sealed record Address(string Line1, string City, string PostalCode, string Country);
public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice);
```

## 4. Write the GetProduct query

A use case is two types: the message and its handler.

```csharp
// src/Shop.Api/Catalog/GetProduct.cs
[Access(Policy = "Catalog.Browse")]
public sealed record GetProduct(string Sku) : IQuery<ProductDto?>;

public sealed record ProductDto(string Sku, string Name, decimal Price);

public sealed class GetProductHandler(ShopDb db) : IQueryHandler<GetProduct, ProductDto?>
{
    public async ValueTask<ProductDto?> HandleAsync(GetProduct query, CancellationToken ct) =>
        await db.Products
            .Where(p => p.Sku == query.Sku)
            .Select(p => new ProductDto(p.Sku, p.Name, p.Price))
            .SingleOrDefaultAsync(ct);
}
```

The query's result type is nullable because an unknown SKU is a normal outcome; the HTTP binding turns a `null` result into a 404. The handler's result type must match the query's exactly. If it does not, the build fails with SNW0001 (no handler for `GetProduct`) instead of failing at runtime.

`[Access]` is needed because you will bind this query to HTTP. Routes are internal until bound, and a bound route without `[Access]` fails the build with SNW0101. The `Catalog.Browse` policy is an ordinary ASP.NET Core authorization policy that you define in step 6.

## 5. Write the PlaceOrder command and OrderPlaced event

```csharp
// src/Shop.Api/Orders/PlaceOrder.cs
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

public sealed record OrderReceipt(Guid OrderId);

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;
```

What each attribute does:

- `[Transactional]` runs the handler in a unit of work. The framework saves your `DbContext` changes, the idempotency receipt and any outbox rows in one transaction after the handler returns. The handler never calls `SaveChangesAsync`.
- `[Idempotent]` stores a receipt keyed by the client's `Idempotency-Key` header. A retried `POST /orders` with the same key returns the original receipt instead of creating a second order. The default window is 24 hours.
- `[Message("orders.order-placed", Version = 1)]` gives the event a stable wire name, which routing and schema checks use. Integration events without it fail the build (SNW0102).
- `[property: OrderingKey]` makes every message about one order run in sequence in every consumer, while different orders run in parallel.

The handler:

```csharp
public sealed class PlaceOrderHandler(ShopDb db, IDispatcher dispatcher, TimeProvider clock)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart = await db.Carts.Include(c => c.Lines).SingleAsync(c => c.Id == cmd.CartId, ct);

        var lines = cart.Lines.Select(l => new OrderLine(l.Sku, l.Quantity, l.UnitPrice)).ToList();
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            CustomerId = cart.CustomerId,
            ShipTo = cmd.ShipTo,
            Lines = lines,
            Total = lines.Sum(l => l.Quantity * l.UnitPrice),
            PlacedAt = clock.GetUtcNow(),
        };

        db.Orders.Add(order);
        db.Carts.Remove(cart);

        // Staged in the outbox; commits with the order, sent after commit
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, lines, order.Total), ct);

        return new OrderReceipt(order.Id);
    }
}
```

A missing cart should be a 404, not a 500. A before hook runs inside the transaction before the handler and can stop the dispatch with a result the HTTP binding maps to ProblemDetails. The generator discovers it; there is nothing to register.

```csharp
public sealed class CartMustExist(ShopDb db) : IBeforeHandler<PlaceOrder>
{
    public async ValueTask<HookResult> BeforeAsync(PlaceOrder cmd, CancellationToken ct) =>
        await db.Carts.AnyAsync(c => c.Id == cmd.CartId, ct)
            ? HookResult.Continue
            : HookResult.NotFound($"Cart {cmd.CartId}");
}
```

## 6. Wire up Program.cs and map the endpoints

```csharp
// src/Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();                       // OpenTelemetry, health checks (Aspire)
builder.AddNpgsqlDbContext<ShopDb>("shopdb");      // connection string from Aspire

builder.Services.AddAuthentication().AddJwtBearer();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Catalog.Browse", p => p.RequireAssertion(_ => true))   // anyone
    .AddPolicy("Orders.Place",   p => p.RequireAuthenticatedUser());

builder.Services.AddSinew(o => o.UseEntityFrameworkCore<ShopDb>());

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    await db.Database.EnsureCreatedAsync();
    await ShopSeed.RunAsync(db);   // one product "LAMP-01" and one cart; your own code
}

app.MapDefaultEndpoints();
app.MapQuery<GetProduct>("/products/{sku}");   // GET; {sku} binds to GetProduct.Sku
app.MapCommand<PlaceOrder>("/orders");         // POST; JSON body binds to PlaceOrder

app.Run();
```

Use EF Core migrations instead of `EnsureCreatedAsync` outside a demo. The framework tables are part of your model through `AddSinewTables()`, so they appear in your migrations.

Now tell the framework where `OrderPlaced` goes. Start with the in-memory transport so you can run without a broker:

```json
// src/Shop.Api/appsettings.json
{
  "Sinew": {
    "Transports": {
      "events": { "Provider": "InMemory" }
    },
    "Routes": { "orders.*": "events" }
  }
}
```

At startup the host checks that every integration event and remote command has a route, and that each route's transport can do what the route needs (here, ordering by `OrderId`). If not, it refuses to start and names the route and the fix.

## 7. Run it with Aspire

Add the hosting packages to the AppHost:

```bash
cd src/Shop.AppHost
dotnet add package Aspire.Hosting.PostgreSQL
dotnet add package Sinew.Aspire
cd ../..
```

```csharp
// src/Shop.AppHost/AppHost.cs
var builder = DistributedApplication.CreateBuilder(args);

var shopdb = builder.AddPostgres("postgres").AddDatabase("shopdb");

builder.AddProject<Projects.Shop_Api>("shop-api")
    .WithReference(shopdb).WaitFor(shopdb)
    .WithSinew();     // dev topology provisioning, telemetry to the dashboard

builder.Build().Run();
```

Create a development token and run the AppHost:

```bash
dotnet user-jwts create --project src/Shop.Api      # prints a bearer token; copy it to TOKEN
dotnet run --project src/Shop.AppHost
```

Open the Aspire dashboard link from the console, find the `shop-api` endpoint, then call it:

```bash
curl https://localhost:7101/products/LAMP-01

curl -X POST https://localhost:7101/orders \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: 3f6d2a52-order-1" \
  -H "Content-Type: application/json" \
  -d '{"cartId":"0f8fad5b-d9cb-469f-a165-70867728950e","shipTo":{"line1":"1 George St","city":"Sydney","postalCode":"2000","country":"AU"}}'
```

The order call returns `200 OK` with `{"orderId":"..."}`. Run the same request again: you get the same receipt and no second order. Change the body and keep the key: you get `409 Conflict`. Call it with a cart ID that does not exist: you get a 404 ProblemDetails from the `CartMustExist` hook. In the dashboard's trace view, one trace covers the HTTP request, the dispatch pipeline, the commit and the in-memory delivery of `OrderPlaced`.

## 8. Add Kafka and Azure Service Bus through configuration

Now send `OrderPlaced` to Kafka and add a payment command that goes to a Service Bus queue. Feature code does not change for the first part; only configuration does.

Add the transports to the API project and the containers to the AppHost:

```bash
dotnet add src/Shop.Api package Sinew.Transport.Kafka
dotnet add src/Shop.Api package Sinew.Transport.AzureServiceBus
dotnet add src/Shop.AppHost package Aspire.Hosting.Kafka
dotnet add src/Shop.AppHost package Aspire.Hosting.Azure.ServiceBus
```

```csharp
// src/Shop.AppHost/AppHost.cs
var shopdb     = builder.AddPostgres("postgres").AddDatabase("shopdb");
var kafka      = builder.AddKafka("kafka").WithKafkaUI();
var serviceBus = builder.AddAzureServiceBus("servicebus").RunAsEmulator();
serviceBus.AddServiceBusQueue("payments");     // the emulator reads its entities at startup

builder.AddProject<Projects.Shop_Api>("shop-api")
    .WithReference(shopdb).WaitFor(shopdb)
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(serviceBus).WaitFor(serviceBus)
    .WithSinew();
```

Replace the `Sinew` section in `appsettings.json`:

```json
{
  "Sinew": {
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "servicebus" }
    },
    "Routes": {
      "orders.*":   "events",
      "payments.*": "commands"
    }
  }
}
```

`OrderPlaced` now goes to the Kafka topic `orders` (one topic per message family), partitioned by `OrderId`. The same handler code runs; changing `"Provider"` was the whole change.

Add the payment command. It has a stable name and no handler in this service, which makes it a **remote command**: `SendAsync` stages it in the outbox for the one service that owns it.

```csharp
// src/Shop.Api/Orders/AuthorizePayment.cs
[Message("payments.authorize-payment", Version = 1)]
public sealed record AuthorizePayment(Guid OrderId, decimal Amount) : ICommand;
```

In `PlaceOrderHandler`, after publishing `OrderPlaced`:

```csharp
await dispatcher.SendAsync(new AuthorizePayment(order.Id, order.Total), ct);
```

::: tip
In the full e-commerce scenario the [checkout saga](/guide/sagas) sends `AuthorizePayment` after stock is reserved. Sending it from the handler keeps this walk-through short.
:::

Run the AppHost again and place an order. In Kafka UI you see one record on `orders` with the `OrderId` as key and CloudEvents headers (`ce_id`, `ce_type`, `ce_source`). The `payments` queue in the emulator holds one `AuthorizePayment` message. Both were written to the outbox in the same transaction as the order, and the relay sent them after commit. If Kafka is stopped when you place the order, the order still succeeds; the outbox rows wait and are sent when Kafka is back.

::: warning
The Service Bus emulator caps messages at 256 KB and has no Microsoft Entra ID support. Test claim-check and managed-identity paths against a real Service Bus namespace.
:::

## 9. Write a test

`Sinew.Testing` runs the real pipeline (admission, access, validation, hooks, unit of work) with the in-memory transport and store, and records what was published and sent.

```bash
dotnet add tests/Shop.Tests package Sinew.Testing
dotnet add tests/Shop.Tests package Microsoft.EntityFrameworkCore.InMemory
```

```csharp
// tests/Shop.Tests/PlaceOrderTests.cs
public sealed class PlaceOrderTests
{
    private static readonly Address ShipTo = new("1 George St", "Sydney", "2000", "AU");

    [Fact]
    public async Task Placing_an_order_publishes_OrderPlaced_and_requests_payment()
    {
        await using var host = await TestHost.StartAsync(s =>
        {
            s.AddDbContext<ShopDb>(o => o
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            s.AddSinew(o => o.UseEntityFrameworkCore<ShopDb>());
        });

        var customerId = Guid.NewGuid();
        var cartId = Guid.NewGuid();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            db.Carts.Add(new Cart
            {
                Id = cartId,
                CustomerId = customerId,
                Lines = [new CartLine { Sku = "LAMP-01", Quantity = 2, UnitPrice = 29.99m }],
            });
            await db.SaveChangesAsync();
        }

        var receipt = await host.SendAsync(new PlaceOrder(cartId, ShipTo), caller: TestCaller.User(customerId));

        var placed = Assert.Single(host.Published<OrderPlaced>());
        Assert.Equal(receipt.OrderId, placed.OrderId);
        Assert.Equal(59.98m, placed.Total);

        var payment = Assert.Single(host.Sent<AuthorizePayment>());
        Assert.Equal(59.98m, payment.Amount);
    }
}
```

```bash
dotnet test
```

The test host replaces the framework store and every transport with in-memory versions, so the test needs no Docker. For a handler-only unit test without a host, construct the handler with a `FakeDispatcher` and assert on `fake.Published` and `fake.Sent`. The [testing guide](/guide/testing) covers tracked activity, controlled time and stubbed transports.

## 10. Inspect what you built

Install the CLI as a local tool and ask it to explain a route:

```bash
dotnet new tool-manifest
dotnet tool install Sinew.Tool
dotnet sinew explain PlaceOrder
# PlaceOrder (command -> OrderReceipt)
#   Access     Orders.Place; callers User | Service
#   Bindings   HTTP POST /orders
#   Pipeline   Telemetry > Admission > Access > Rate limit > Validation >
#              Resource authorization (none) > Behaviors (none) >
#              Unit of work (idempotency receipt, outbox) > before: CartMustExist > PlaceOrderHandler
#   Emits      OrderPlaced -> orders.* -> events (Kafka, topic orders, key OrderId)
#              AuthorizePayment -> payments.* -> commands (AzureServiceBus, queue payments)
```

`dotnet sinew manifest` writes the same information as JSON. Commit it, and CI runs `dotnet sinew diff --base manifest.json` on every pull request: if someone widens `Orders.Place` to agents or makes a breaking change to `OrderPlaced`, the build fails until a code owner approves.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Build error SNW0101 on `PlaceOrder` | Bound with `MapCommand` but no `[Access]` | Add `[Access(Policy = "...")]` |
| Build error SNW0102 on `OrderPlaced` | Integration event without `[Message]` | Add a stable name and version |
| Host refuses to start: no route for `orders.order-placed` | `Routes` has no matching pattern | Add `"orders.*": "events"` |
| Host refuses to start: transport cannot order by `OrderId` | Ordered route on a transport or mode with no per-key ordering | Use Kafka consumer groups or Service Bus sessions, or shard the route; see [partitioning](/guide/messaging/partitioning) |
| `POST /orders` returns 401 | Missing or expired development token | Run `dotnet user-jwts create` again |
| Outbox rows not sent | Broker container not ready | Check the dashboard; rows wait in the outbox and are sent when the broker is reachable |

## Next steps

- Consume `OrderPlaced` in an Inventory service: [handlers](/guide/handlers/) and [sending and publishing](/guide/messaging/sending-and-publishing).
- Coordinate stock and payment with the [checkout saga](/guide/sagas).
- Check that a customer can only order from their own cart with a resource authorizer: [access](/guide/security/access).
- Add retries for the payment gateway: [error handling](/guide/handlers/error-handling).
- Learn the vocabulary: [concepts](/introduction/concepts).

## Related

- [Concepts](/introduction/concepts)
- [Configuration](/guide/configuration)
- [HTTP bindings](/guide/http)
- [Durability and the outbox](/guide/durability/)
- [Hosting with Aspire](/guide/hosting)
- [Testing](/guide/testing)
