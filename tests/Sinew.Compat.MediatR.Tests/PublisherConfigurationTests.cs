using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CompatTests.Shop;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace CompatTests;

public class PublisherConfigurationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] ScopesSeenBy(TestHost host) =>
        [.. host.Services.GetRequiredService<ShopLog>().Entries.Where(e => e.StartsWith("scope:", StringComparison.Ordinal))];

    [Fact]
    public async Task Notification_handlers_run_one_after_another_in_the_callers_scope_by_default()
    {
        await using var host = await ShopHost.StartAsync();

        await host.InScopeAsync(m => m.Publish(new StockLevelChanged("SKU-1"), Ct));

        var scopes = ScopesSeenBy(host);
        Assert.Equal(2, scopes.Length);
        Assert.Single(scopes.Distinct());
    }

    [Fact]
    public async Task TaskWhenAllPublisher_runs_the_handlers_concurrently_each_in_its_own_scope()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.NotificationPublisherType = typeof(TaskWhenAllPublisher));

        await host.InScopeAsync(m => m.Publish(new StockLevelChanged("SKU-1"), Ct));

        Assert.Equal(2, ScopesSeenBy(host).Distinct().Count());
    }

    [Fact]
    public async Task ForeachAwaitPublisher_set_in_the_MediatR_configuration_overrides_an_earlier_native_default()
    {
        await using var host = await TestHost.StartAsync(
            modules: s => s.AddTestsModule(),
            configure: o =>
            {
                o.DefaultPublishStrategy = PublishStrategy.Parallel;
                o.UseMediatRCompatibility(cfg => cfg.NotificationPublisherType = typeof(ForeachAwaitPublisher));
            },
            services: s => s.AddSingleton<ShopLog>().AddSingleton<AuditLog>().AddScoped<ScopeMarker>());

        await host.InScopeAsync(m => m.Publish(new StockLevelChanged("SKU-1"), Ct));

        Assert.Single(ScopesSeenBy(host).Distinct());
    }

    [Fact]
    public async Task Leaving_NotificationPublisherType_alone_keeps_the_native_default_strategy()
    {
        await using var host = await TestHost.StartAsync(
            modules: s => s.AddTestsModule(),
            configure: o =>
            {
                o.DefaultPublishStrategy = PublishStrategy.Parallel;
                o.UseMediatRCompatibility();
            },
            services: s => s.AddSingleton<ShopLog>().AddSingleton<AuditLog>().AddScoped<ScopeMarker>());

        await host.InScopeAsync(m => m.Publish(new StockLevelChanged("SKU-1"), Ct));

        Assert.Equal(2, ScopesSeenBy(host).Distinct().Count());
    }

    [Fact]
    public void NotificationPublisherType_defaults_to_ForeachAwaitPublisher()
    {
        Assert.Equal(typeof(ForeachAwaitPublisher), new MediatRServiceConfiguration().NotificationPublisherType);
    }

    [Fact]
    public void NotificationPublisherType_rejects_a_custom_publisher_and_names_the_supported_ones()
    {
        var cfg = new MediatRServiceConfiguration();

        var error = Assert.Throws<ArgumentException>(() => cfg.NotificationPublisherType = typeof(string));

        Assert.Contains("ForeachAwaitPublisher", error.Message, StringComparison.Ordinal);
        Assert.Contains("TaskWhenAllPublisher", error.Message, StringComparison.Ordinal);
    }
}
