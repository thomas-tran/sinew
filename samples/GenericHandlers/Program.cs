using System;
using GenericHandlers;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

// AddGenericHandlersModule() is generated from the handlers in this project, including the closed generic ones.
var services = new ServiceCollection()
    .AddSinew()
    .AddGenericHandlersModule();

await using var provider = services.BuildServiceProvider(validateScopes: true);

await using (var scope = provider.CreateAsyncScope())
{
    scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-startup"));
    var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

    await dispatcher.SendAsync(Messages.NewProduct("Espresso machine"));
    await dispatcher.SendAsync(Messages.NewCustomer("Ada"));

    var first = await dispatcher.SendAsync(Messages.ProductTally());
    var second = await dispatcher.SendAsync(Messages.ProductTally());
    Console.WriteLine($"Tally after two dispatches: {first}, {second}");
}
