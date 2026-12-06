using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Lifetimes;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class LifetimesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // #region test-handler-lifetimes
    [Fact]
    public void The_generated_module_registers_each_handler_with_the_lifetime_it_declares()
    {
        var services = new ServiceCollection().AddDocSamplesModule();

        Assert.Equal(ServiceLifetime.Singleton, services.Single(d => d.ServiceType == typeof(GetRateHandler)).Lifetime);
        Assert.Equal(ServiceLifetime.Transient, services.Single(d => d.ServiceType == typeof(SendReceiptHandler)).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, services.Single(d => d.ServiceType == typeof(GetOpenOrdersHandler)).Lifetime);
    }
    // #endregion test-handler-lifetimes

    [Fact]
    public async Task A_singleton_handler_answers_a_dispatch()
    {
        await using var host = await TestHost.StartAsync(s => s.AddDocSamplesModule());

        var rate = await host.SendAsync(new GetRate("EUR"), ct: Ct);

        Assert.Equal(1.08m, rate);
    }
}
