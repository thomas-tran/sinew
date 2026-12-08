using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Transport.AzureFunctions.Tests;

public class RegistrationTests
{
    [Fact]
    public void The_adapter_is_a_singleton()
    {
        var services = new ServiceCollection().AddSinewServiceBusTrigger();
        using var provider = services.BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<ServiceBusTriggerAdapter>(), provider.GetRequiredService<ServiceBusTriggerAdapter>());
    }

    [Fact]
    public async Task Without_messaging_the_consumer_overload_explains_what_to_register()
    {
        using var provider = new ServiceCollection().AddSinewServiceBusTrigger().BuildServiceProvider();
        var adapter = provider.GetRequiredService<ServiceBusTriggerAdapter>();
        var message = await new FunctionsHarness().OrderPlacedAsync();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await adapter.HandleAsync("orders-consumer", message, new FakeActions(), TestContext.Current.CancellationToken));

        Assert.Contains("AddSinewMessaging", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_consumer_name_is_refused_with_the_declared_names()
    {
        var services = new ServiceCollection();
        services.AddSinew();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddContract(FunctionsJsonContext.Default.OrderPlaced, destination: "orders");
            messaging.Subscribe("orders", "orders-consumer");
            messaging.UseHost(host => host.RunReceivers = false);
        });
        services.AddSinewServiceBusTrigger();
        await using var provider = services.BuildServiceProvider();
        var adapter = provider.GetRequiredService<ServiceBusTriggerAdapter>();
        var message = await new FunctionsHarness().OrderPlacedAsync();

        var failure = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await adapter.HandleAsync("nobody", message, new FakeActions(), TestContext.Current.CancellationToken));

        Assert.Contains("orders-consumer", failure.Message, StringComparison.Ordinal);
    }
}
