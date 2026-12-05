using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class RegistrationTests
{
    [Fact]
    public void AddSinew_called_twice_accumulates_options_on_one_instance()
    {
        var services = new ServiceCollection()
            .AddSinew(o => o.MaxNestingDepth = 3)
            .AddSinew(o => o.DefaultPublishStrategy = PublishStrategy.Parallel);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<SinewOptions>();

        Assert.Equal(3, options.MaxNestingDepth);
        Assert.Equal(PublishStrategy.Parallel, options.DefaultPublishStrategy);
        Assert.Single(services, d => d.ServiceType == typeof(SinewOptions));
    }

    [Fact]
    public void AddTestsModule_called_twice_registers_each_service_once()
    {
        var once = new ServiceCollection().AddSinew().AddTestsModule();
        var twice = new ServiceCollection().AddSinew().AddTestsModule().AddTestsModule();

        Assert.Equal(once.Count, twice.Count);
    }

    [Fact]
    public async Task Publish_after_a_double_registration_runs_each_handler_once()
    {
        var services = new ServiceCollection()
            .AddSingleton<CallLog>()
            .AddSinew()
            .AddTestsModule()
            .AddTestsModule();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCallers.System());

        await scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .PublishAsync(new OrderPlaced(Guid.NewGuid()), TestContext.Current.CancellationToken);

        Assert.Equal(["email", "reserve-stock"], provider.GetRequiredService<CallLog>().Entries);
    }
}
