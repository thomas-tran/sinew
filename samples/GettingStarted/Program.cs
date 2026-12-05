using System;
using GettingStarted;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

// AddGettingStartedModule() is generated from the handlers in this project.
var services = new ServiceCollection()
    .AddSingleton<Catalogue>()
    .AddSingleton<IAccessPolicyEvaluator, SamplePolicies>()
    .AddSinew()
    .AddGettingStartedModule();

await using var provider = services.BuildServiceProvider(validateScopes: true);

// An entry adapter creates a scope per request and sets the verified caller once. This program is its own entry.
await using (var scope = provider.CreateAsyncScope())
{
    scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-startup"));
    var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

    var product = await dispatcher.SendAsync(new GetProduct("SKU-1"));
    Console.WriteLine($"Product: {product?.Name} at {product?.Price:F2}");

    var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2));
    Console.WriteLine($"Order {receipt.OrderId} total {receipt.Total:F2}");

    var invalid = await dispatcher.TrySendAsync(new PlaceOrder("SKU-1", 0));
    Console.WriteLine($"Quantity 0: {invalid.Failure} - {invalid.Problem?.Errors?[nameof(PlaceOrder.Quantity)][0]}");
}
