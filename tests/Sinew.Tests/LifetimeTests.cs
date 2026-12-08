using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>What each handler lifetime does at run time, through the real container with scope validation on.</summary>
public class LifetimeTests
{
    [Fact]
    public async Task Singleton_handler_is_one_instance_across_dispatches_and_scopes()
    {
        await using var harness = Harness.Create();
        var first = await harness.Send(new WhoHandlesSingleton());
        var second = await harness.Send(new WhoHandlesSingleton());

        var otherScope = await SendInNewScope(harness, new WhoHandlesSingleton());

        Assert.Equal(first, second);
        Assert.Equal(first, otherScope);
    }

    [Fact]
    public async Task Scoped_handler_is_one_instance_per_scope()
    {
        await using var harness = Harness.Create();
        var first = await harness.Send(new WhoHandlesScoped());
        var second = await harness.Send(new WhoHandlesScoped());

        var otherScope = await SendInNewScope(harness, new WhoHandlesScoped());

        Assert.Equal(first, second);
        Assert.NotEqual(first, otherScope);
    }

    [Fact]
    public async Task Transient_handler_is_a_new_instance_for_every_dispatch()
    {
        await using var harness = Harness.Create();

        var first = await harness.Send(new WhoHandlesTransient());
        var second = await harness.Send(new WhoHandlesTransient());

        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Scoped_handler_is_disposed_when_its_scope_ends_and_not_before()
    {
        await using var harness = Harness.Create();
        await using (var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            await Dispatch(scope, new DisposeScoped());

            Assert.Empty(harness.Log.Entries);
        }

        Assert.Equal(["disposed:scoped"], harness.Log.Entries);
    }

    [Fact]
    public async Task Transient_handler_is_disposed_with_the_scope_that_resolved_it_not_after_the_dispatch()
    {
        await using var harness = Harness.Create();
        await using (var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            await Dispatch(scope, new DisposeTransient());
            await Dispatch(scope, new DisposeTransient());

            Assert.Empty(harness.Log.Entries);
        }

        Assert.Equal(["disposed:transient", "disposed:transient"], harness.Log.Entries);
    }

    [Fact]
    public async Task Singleton_handler_is_not_disposed_when_a_scope_ends_but_when_the_container_does()
    {
        var harness = Harness.Create();
        var log = harness.Log;
        await using (var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            await Dispatch(scope, new DisposeSingleton());
        }

        Assert.Empty(log.Entries);

        await harness.DisposeAsync();

        Assert.Equal(["disposed:singleton"], log.Entries);
    }

    [Fact]
    public async Task Singleton_handler_that_depends_on_a_scoped_service_fails_scope_validation_when_it_is_first_used()
    {
        await using var harness = Harness.Create(configure: services => services.AddScoped<StockLevels>());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Send(new WhoHandlesCaptive()));

        Assert.Contains(nameof(StockLevels), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Event_handlers_follow_their_own_lifetime_in_one_publish()
    {
        await using var harness = Harness.Create();

        await harness.Publish(new LifetimeEvent("a"));
        await harness.Publish(new LifetimeEvent("b"));

        var entries = harness.Log.Entries;
        var singleton = entries.Where(e => e.StartsWith("event-singleton:", StringComparison.Ordinal)).Distinct().ToList();
        var transient = entries.Where(e => e.StartsWith("event-transient:", StringComparison.Ordinal)).Distinct().ToList();
        Assert.Single(singleton);
        Assert.Equal(2, transient.Count);
    }

    private static async Task<T> SendInNewScope<T>(Harness harness, IQuery<T> query)
    {
        await using var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        return await Dispatch(scope, query);
    }

    private static async Task<T> Dispatch<T>(AsyncServiceScope scope, IQuery<T> query)
    {
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCallers.System());
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(query, TestContext.Current.CancellationToken);
    }
}
