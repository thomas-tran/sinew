using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OutboxShop;
using Sinew;

// Start a PostgreSQL first, for example:
//   docker run --rm -d -p 5432:5432 -e POSTGRES_PASSWORD=<choose-a-password> postgres:17.6-alpine
// then pass its connection string as the first argument or in OUTBOXSHOP_POSTGRES.
var connectionString = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("OUTBOXSHOP_POSTGRES");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Pass a PostgreSQL connection string as the first argument or set OUTBOXSHOP_POSTGRES.");
    return 2;
}

await using var database = NpgsqlDataSource.Create(connectionString);

// The host runs the outbox relay and the inventory receiver. Stopping it (Ctrl+C in a real service) drains deliveries in flight.
// #region run-host
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddShop(database);
using var host = builder.Build();
await ShopDatabase.EnsureAsync(database, host.Services.GetRequiredService<TimeProvider>(), CancellationToken.None);
await host.StartAsync();
// #endregion run-host

await using (var scope = host.Services.CreateAsyncScope())
{
    scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("outbox-shop-demo"));
    var receipt = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder("SKU-1", 2));
    Console.WriteLine($"Order {receipt.OrderId} committed with its OrderPlaced event.");
}

// The demo waits for the reservation by reading the table; the handler's transaction commits it together with the inbox record.
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
while (await ShopDatabase.CountAsync(database, "reservations", deadline.Token) < 1)
{
    await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
}

Console.WriteLine($"Orders: {await ShopDatabase.CountAsync(database, "orders", CancellationToken.None)}, reservations: {await ShopDatabase.CountAsync(database, "reservations", CancellationToken.None)}.");
// #region stop-host
await host.StopAsync();
// #endregion stop-host
return 0;
