# EF Core

The EF Core store makes your `DbContext` the unit of work. Your handler adds and changes entities as usual; after it returns, the framework calls `SaveChangesAsync` once, writes the outbox, receipt and dedupe rows on the same connection, and commits everything in one transaction. It runs over the PostgreSQL and SQL Server EF Core providers and uses the [PostgreSQL](/guide/stores/postgresql) or [SQL Server](/guide/stores/sql-server) store underneath for claims, CDC and cleanup, so everything on those pages applies here too.

Use it when the service already uses EF Core. Orders and Inventory in the e-commerce scenario do.

## Quick start

Reference `Sinew.Store.EntityFrameworkCore` and register your `DbContext` normally.

```csharp
builder.Services.AddDbContext<OrdersDb>(db =>
    db.UseNpgsql(builder.Configuration.GetConnectionString("Orders")));

builder.Services.AddSinew(o =>
{
    o.UseEntityFrameworkCore<OrdersDb>();
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("orders.*").To("events");
});
```

```json
{
  "Sinew": {
    "Store": { "Provider": "EntityFrameworkCore" }
  }
}
```

The handler never calls `SaveChangesAsync`:

```csharp
public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);
        return new OrderReceipt(order.Id);
    }
}
```

## How the unit of work uses your DbContext

The framework resolves the same scoped `OrdersDb` instance your handler receives. For a transactional route:

1. Wraps the whole unit of work in the context's execution strategy (`Database.CreateExecutionStrategy()`), so `EnableRetryOnFailure` works with the explicit transaction.
2. Begins a transaction with `Database.BeginTransactionAsync`.
3. Reserves the idempotency receipt, when the command is `[Idempotent]`.
4. Runs before hooks, the handler and after hooks.
5. Calls `SaveChangesAsync` once.
6. Writes outbox, receipt, saga and dedupe rows on the same `DbConnection` and transaction.
7. Commits, then signals the relay and runs after-commit hooks.

If the execution strategy retries after a transient failure (a failover, a dropped connection), steps 2 to 7 run again from a clean change tracker. The previous attempt rolled back, so nothing it staged survives. Anything the handler did outside the database, such as a payment gateway call, did happen, which is why outbound calls take `IMessageContext.IdempotencyKey` (see [idempotency](/guide/durability/idempotency#layer-5-downstream-calls)).

### Two kinds of writes, two timings

| Write | When it reaches the database |
|---|---|
| Tracked changes (`Add`, property changes, `Remove`) | At step 5, after the handler returns |
| `ExecuteUpdateAsync`, `ExecuteDeleteAsync`, `FromSql` writes | Immediately, inside the open transaction |

Both commit or roll back together. The timing matters only when one depends on the other: an `ExecuteUpdateAsync` cannot see a row you added with `Add` in the same handler, because that row has not been saved yet.

## Conditional updates with ExecuteUpdate

For contended rows, a conditional `ExecuteUpdateAsync` beats read-modify-write: there is no window between reading `Available` and writing it, so two consumers reserving the same SKU cannot oversell.

```csharp
public sealed class ReserveStock(InventoryDb db, IUnitOfWork uow, IDispatcher dispatcher)
    : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        await using var savepoint = await uow.SavepointAsync(ct);

        foreach (var line in evt.Lines)
        {
            var updated = await db.Stock
                .Where(s => s.Sku == line.Sku && s.Available >= line.Quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Available, x => x.Available - line.Quantity), ct);

            if (updated == 0)
            {
                await savepoint.RollbackAsync(ct);   // undo earlier lines, keep the transaction
                await dispatcher.PublishAsync(new StockReservationFailed(evt.OrderId, line.Sku), ct);
                return;
            }
        }

        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

### Hot SKUs: bucketed stock

During a flash sale, every reservation for one SKU contends on one row lock. Keep the SKU's stock in N bucket rows. Take from one bucket chosen by hash, fall back to the others, and split the quantity across buckets when no single bucket has enough. The sale is no longer serialized on one lock, and it never reports a false out-of-stock.

```csharp
private static async ValueTask<bool> TryReserveAsync(InventoryDb db, string sku, int quantity, Guid orderId, CancellationToken ct)
{
    const int Buckets = 16;
    var start = (int)((uint)orderId.GetHashCode() % Buckets);

    // Fast path: one bucket has enough
    for (var i = 0; i < Buckets; i++)
    {
        var bucket = (start + i) % Buckets;
        var taken = await db.StockBuckets
            .Where(b => b.Sku == sku && b.Bucket == bucket && b.Available >= quantity)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Available, b => b.Available - quantity), ct);
        if (taken == 1) return true;
    }

    // Slow path: split across buckets, each step conditional
    var remaining = quantity;
    var buckets = await db.StockBuckets.Where(b => b.Sku == sku && b.Available > 0)
        .OrderByDescending(b => b.Available).Select(b => new { b.Bucket, b.Available }).ToListAsync(ct);

    foreach (var b in buckets)
    {
        var take = Math.Min(remaining, b.Available);
        var taken = await db.StockBuckets
            .Where(x => x.Sku == sku && x.Bucket == b.Bucket && x.Available >= take)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Available, x => x.Available - take), ct);
        if (taken == 1 && (remaining -= take) == 0) return true;
    }

    return false;   // caller rolls back to its savepoint
}
```

A background job rebalances the buckets. See [scale tiers](/guide/hyperscale/scale-tiers) for when to turn this on.

## Savepoints

`IUnitOfWork.SavepointAsync` maps to EF Core's `CreateSavepointAsync` and adds two things the database cannot do alone:

- **Before creating the savepoint, it saves pending tracked changes**, so they are on the correct side of it.
- **`RollbackAsync` undoes three things**: database writes after the savepoint (`RollbackToSavepointAsync`), messages staged after it, and change-tracker state changed after it. Entries added after the savepoint are detached; entries modified or deleted after it are reset to their values at the savepoint.

Disposing a savepoint without rolling back releases it and keeps the work. A savepoint never ends the transaction: the dedupe record and anything published after the rollback, such as `StockReservationFailed`, still commit.

## Optimistic concurrency

Mark a version column as a concurrency token and let a conflict retry the message:

```csharp
modelBuilder.Entity<Order>().Property(o => o.Version).IsConcurrencyToken();

o.Errors.For<CancelOrder>().On<DbUpdateConcurrencyException>().RetryInline(3);
```

A retry runs the whole unit of work again with a fresh change tracker, so the handler sees the winning write. Saga state uses the same mechanism internally.

## One DbContext per unit of work

**Rule: a unit of work owns one connection and one transaction.** The `DbContext` type you pass to `UseEntityFrameworkCore<T>()` owns it.

- **Another `DbContext` on the same database** can join, sharing the connection and transaction. Enlist it explicitly:

  ```csharp
  o.UseEntityFrameworkCore<OrdersDb>(ef => ef.Enlist<OrderAuditDb>());
  ```

- **A `DbContext` on a different database** cannot be part of the unit of work. Its writes are not atomic with the outbox and are not covered by dedupe. Startup reports any transactional handler that injects a `DbContext` that is neither the unit of work's nor enlisted.
- **Modular monoliths** give each module its own `DbContext` and its own store (its own schema). Modules talk through durable local queues, not by sharing a transaction. Analyzer SNW0501 enforces the module boundary.

## Framework tables and migrations

You have two choices. Pick one per service and stick to it.

**A. Keep framework tables out of your model (default).** The framework owns its schema and you migrate it separately:

```bash
dotnet ef database update
dotnet sinew store migrate --provider PostgreSql --connection "$ORDERS_DB_OWNER"
```

For a single reviewed script:

```bash
dotnet ef migrations script --idempotent --output app.sql
dotnet sinew store script --provider PostgreSql --output sinew.sql
```

**B. Include framework tables in your EF Core migrations.** Add them to your model, and your migrations will contain them. When you upgrade the Sinew package, the next `migrations add` picks up its schema changes.

```csharp
public sealed class OrdersDb(DbContextOptions<OrdersDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddSinewTables();   // maps sinew.* tables for migrations only
        // your mappings...
    }
}
```

```bash
dotnet ef migrations add Sinew_4_1
```

Option B suits teams whose release pipeline only runs EF Core migrations. Option A keeps framework upgrades out of your migration history and is the only option when the CDC publication or capture instance must be managed (both are created by `store migrate`). With option B and CDC, run `store migrate --cdc-only` after `database update`.

With `Migrations = Validate` (the default outside Development), the host checks the framework schema version at startup either way.

## Tenancy

For the shared model with row-level security, nothing changes in your `DbContext`: the store sets the tenant on the connection at the start of each transaction (see the PostgreSQL and SQL Server pages). You can add a global query filter as a second line of defence:

```csharp
modelBuilder.Entity<Order>().HasQueryFilter(o => o.TenantId == _tenant.Id);
```

For database-per-tenant, the framework creates the `DbContext` per tenant through a factory, using the connection the tenant catalog resolves:

```csharp
o.UseEntityFrameworkCore<OrdersDb>(ef =>
    ef.PerTenant((tenant, connectionString, options) => options.UseNpgsql(connectionString)));
```

Use `AddDbContextPool` only for the shared model; pooled contexts with per-tenant connections are not supported. See [multi-tenancy](/guide/multi-tenancy).

## Limits

| Limit | Detail |
|---|---|
| Providers | Npgsql and SQL Server EF Core providers. Other providers are rejected at startup |
| Native AOT | EF Core's own AOT support is limited. Services that must publish with Native AOT use the PostgreSQL or SQL Server store with ADO.NET or Dapper |
| Tracked-change timing | Tracked changes save after the handler; `ExecuteUpdate` runs immediately |
| `SaveChangesAsync` in handlers | Commits nothing early (the transaction is still open), but flushes changes before the handler has finished deciding; leave it to the unit of work |
| Second database | Not atomic; use a message to the service that owns it |

## Testing

Test against the real provider in a container. SQLite and the EF Core in-memory provider do not behave like PostgreSQL or SQL Server for locking, savepoints and `ExecuteUpdate` concurrency, so they hide exactly the bugs the conditional update prevents.

```csharp
[Fact]
public async Task Out_of_stock_rolls_back_earlier_lines_but_publishes_failure()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddInventoryModule();
        s.ConfigureSinew(o => o.UseEntityFrameworkCore<InventoryDb>());
    });
    await SeedStockAsync(host, ("SKU-1", 10), ("SKU-2", 0));

    await host.DeliverAsync(new OrderPlaced(orderId, customerId,
        [new OrderLine("SKU-1", 2), new OrderLine("SKU-2", 1)], 40m));

    (await StockOf(host, "SKU-1")).Should().Be(10);   // savepoint rolled back line 1
    host.Published<StockReservationFailed>().Should().ContainSingle(e => e.Sku == "SKU-2");
}
```

## Related

- [Durable messaging](/guide/durability/)
- [PostgreSQL](/guide/stores/postgresql)
- [SQL Server](/guide/stores/sql-server)
- [Idempotency](/guide/durability/idempotency)
- [Hosting and modular monoliths](/guide/hosting)
- [Multi-tenancy](/guide/multi-tenancy)
