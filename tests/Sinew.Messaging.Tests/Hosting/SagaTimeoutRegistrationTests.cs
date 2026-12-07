using System;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// A saga with a timeout stages <see cref="SagaTimeout"/>, so the contract must be registered. The builder is the only place a
/// service registers contracts when it uses <c>AddSinewMessaging</c>, so it has to be able to add this one.
/// </summary>
public class SagaTimeoutRegistrationTests
{
    [Fact]
    public void AddSagaTimeouts_registers_the_timeout_contract_for_the_destination()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddSagaTimeouts("orders");
        });
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<ContractRegistry>();

        Assert.True(registry.TryGetByType(typeof(SagaTimeout), out var entry));
        Assert.Equal("orders", entry.Destination);
        Assert.Equal(SagaContracts.TimeoutWireName, entry.Key.Name);
    }

    [Fact]
    public void AddSagaTimeouts_twice_fails_because_the_contract_is_already_registered()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddSagaTimeouts("orders");
            messaging.AddSagaTimeouts("orders");
        }));
    }
}
