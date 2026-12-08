using System;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Shop;
using Sinew;

var services = new ServiceCollection();
services.AddSingleton<Catalogue>();

// #region registration
// Was: services.AddMediatR(cfg => { cfg.RegisterServicesFromAssemblyContaining<Program>(); ...behaviors... });
// Same behaviors in the same order; no assembly scanning, because the source generator finds the handlers at build time.
services.AddSinew(o => o.UseMediatRCompatibility(cfg =>
{
    cfg.AddOpenBehavior(typeof(LoggingBehavior<,>));
    cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
}));

// New line: registers the handlers the generator found in this project (generated from the assembly name).
services.AddFromMediatRModule();
// #endregion registration

await using var provider = services.BuildServiceProvider(validateScopes: true);

// New lines: IMediator is scoped now and Sinew fails closed without a caller. A web host sets the caller from the
// authenticated user once per request; this console program is its own entry point, so it runs as the system.
// #region scope-and-caller
await using var scope = provider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("migration-sample"));

var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
// #endregion scope-and-caller

Console.WriteLine("Query:");
var product = await mediator.Send(new GetProduct("SKU-1"));
Console.WriteLine($"  {product?.Name} at {product?.Price:F2}");

Console.WriteLine("Command that publishes a notification:");
var receipt = await mediator.Send(new PlaceOrder("SKU-1", 2));
Console.WriteLine($"  Order {receipt.OrderId} total {receipt.Total:F2}");

Console.WriteLine("Request without a response:");
await mediator.Send(new CancelOrder(receipt.OrderId));

Console.WriteLine("Rejected by the validation behavior:");
try
{
    await mediator.Send(new PlaceOrder("SKU-1", 0));
}
catch (ArgumentException ex)
{
    Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}");
}
