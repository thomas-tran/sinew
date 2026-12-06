using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OutboxShop;
using Sinew;
using Sinew.Messaging;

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
await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), CancellationToken.None);

using var stopping = new CancellationTokenSource();
await using var receiver = await Inventory.SubscribeAsync(provider, stopping.Token);

// The relay sends committed rows. A real service runs it from a hosted service; here it runs for the length of the demo.
var relay = provider.GetRequiredService<OutboxRelay>();
var relayLoop = relay.RunAsync(stopping.Token);

await using (var scope = provider.CreateAsyncScope())
{
    scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("outbox-shop-demo"));
    var receipt = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder("SKU-1", 2));
    Console.WriteLine($"Order {receipt.OrderId} committed with its OrderPlaced event.");
}

await provider.GetRequiredService<InventoryProgress>().WaitForAsync(1, stopping.Token);
Console.WriteLine($"Orders: {await ShopDatabase.CountAsync(database, "orders", stopping.Token)}, reservations: {await ShopDatabase.CountAsync(database, "reservations", stopping.Token)}.");

await stopping.CancelAsync();
await relayLoop;
return 0;
