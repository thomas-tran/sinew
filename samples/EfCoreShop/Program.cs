using System;
using System.Threading;
using EfCoreShop;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Messaging;

// Start a database first, for example:
//   docker run --rm -d -p 5432:5432 -e POSTGRES_PASSWORD=<choose-a-password> postgres:17.6-alpine
// then run: EfCoreShop postgres "<connection string>"   or   EfCoreShop sqlserver "<connection string>"
if (args.Length < 2 || args[0] is not ("postgres" or "sqlserver"))
{
    Console.Error.WriteLine("Usage: EfCoreShop (postgres|sqlserver) <connection string>");
    return 2;
}

var connectionString = args[1];
Func<DbContextOptionsBuilder, DbContextOptionsBuilder> useDatabase = args[0] == "postgres"
    ? options => options.UseNpgsql(connectionString)
    : options => options.UseSqlServer(connectionString);

await using var provider = new ServiceCollection().AddShop(useDatabase).BuildServiceProvider(validateScopes: true);
await using (var setup = provider.CreateAsyncScope())
{
    await ShopDatabase.EnsureAsync(setup.ServiceProvider.GetRequiredService<ShopDb>(), provider.GetRequiredService<TimeProvider>(), CancellationToken.None);
}

using var stopping = new CancellationTokenSource();
await using var receiver = await Inventory.SubscribeAsync(provider, stopping.Token);

// The relay sends committed rows. A real service runs it from a hosted service; here it runs for the length of the demo.
var relayLoop = provider.GetRequiredService<OutboxRelay>().RunAsync(stopping.Token);

await using (var scope = provider.CreateAsyncScope())
{
    scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("efcore-shop-demo"));
    var receipt = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder("SKU-1", 2));
    Console.WriteLine($"Order {receipt.OrderId} committed with its OrderPlaced event.");
}

await provider.GetRequiredService<InventoryProgress>().WaitForAsync(1, stopping.Token);
await using (var scope = provider.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    Console.WriteLine($"Orders: {await db.Orders.CountAsync()}, reservations: {await db.Reservations.CountAsync()}.");
}

await stopping.CancelAsync();
await relayLoop;
return 0;
