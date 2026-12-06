using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using StorageQueuesShop;

// Start Azurite first (the Microsoft Azure Storage emulator), for example:
//   docker run --rm -d -p 10001:10001 mcr.microsoft.com/azure-storage/azurite azurite-queue --queueHost 0.0.0.0 --skipApiVersionCheck
// then run with the default connection string, or pass a storage account connection string as the first argument or in STORAGEQUEUESSHOP_CONNECTION.
var connectionString = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("STORAGEQUEUESSHOP_CONNECTION") ?? "UseDevelopmentStorage=true";

await using var provider = new ServiceCollection().AddShop(connectionString).BuildServiceProvider(validateScopes: true);
using var stopping = new CancellationTokenSource();
await using var receiver = await Inventory.SubscribeAsync(provider, stopping.Token);

// The relay sends committed rows. A real service runs it from a hosted service; here it runs for the length of the demo.
var relayLoop = provider.GetRequiredService<OutboxRelay>().RunAsync(stopping.Token);

var orderId = await Orders.PlaceAsync(provider, "SKU-1", 2, stopping.Token);
Console.WriteLine($"Order {orderId} staged with its OrderPlaced event.");

await provider.GetRequiredService<InventoryLedger>().WaitForAsync(1, stopping.Token);
Console.WriteLine($"Reserved orders: {provider.GetRequiredService<InventoryLedger>().ReservedOrders}.");

await stopping.CancelAsync();
await relayLoop;
