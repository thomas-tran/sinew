using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Events;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class EventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValueTask<TestHost> StartAsync(Action<SinewOptions>? configure = null) =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            configure,
            s => s
                .AddSingleton<HandlerLog>()
                .AddSingleton<CartReminders>()
                .AddSingleton<CartTotals>()
                .AddSingleton<RecommendationCache>()
                .AddSingleton<RecentlyViewedStore>());

    [Fact]
    public async Task A_command_handler_publishes_a_local_event_and_the_handler_runs_before_SendAsync_returns()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();

        await host.SendAsync(new AbandonCart(cartId, Guid.NewGuid()), ct: Ct);

        Assert.Equal([cartId], host.Services.GetRequiredService<CartReminders>().Carts);
    }

    // #region test-sequential
    [Fact]
    public async Task Sequential_handlers_run_in_full_type_name_order_and_may_publish_further_events()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();

        await host.PublishAsync(new CartItemAdded(cartId, "LAMP-01", 2), ct: Ct);

        Assert.Equal(["RecalculateCartTotals", "RecordCartActivity"], host.Services.GetRequiredService<HandlerLog>().Entries);
        Assert.Equal(20m, Assert.Single(host.Messages.PublishedOf<CartTotalsChanged>()).Total);
    }
    // #endregion test-sequential

    [Fact]
    public async Task Parallel_handlers_all_run()
    {
        await using var host = await StartAsync();

        await host.PublishAsync(new ProductPageRendered("LAMP-01", "customer-1"), ct: Ct);

        Assert.True(host.Services.GetRequiredService<RecommendationCache>().IsWarm("LAMP-01"));
        Assert.Equal([("customer-1", "LAMP-01")], host.Services.GetRequiredService<RecentlyViewedStore>().Views);
    }

    // #region test-parallel-failure
    [Fact]
    public async Task Parallel_publish_runs_every_handler_then_throws_an_AggregateException()
    {
        await using var host = await StartAsync();

        var failure = await Assert.ThrowsAsync<AggregateException>(
            async () => await host.PublishAsync(new PriceChanged("LAMP-01", 31m), ct: Ct));

        Assert.Equal("The marketplace API is down.", Assert.Single(failure.InnerExceptions).Message);
        Assert.Equal(["RefreshPriceLabels"], host.Services.GetRequiredService<HandlerLog>().Entries);
    }
    // #endregion test-parallel-failure

    // #region test-sequential-failure
    [Fact]
    public async Task Sequential_publish_stops_at_the_first_failure_and_rethrows_it()
    {
        await using var host = await StartAsync();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await host.PublishAsync(new StockAdjusted("LAMP-01", -1), ct: Ct));

        Assert.Equal("The warehouse system rejected the adjustment.", failure.Message);
        Assert.Empty(host.Services.GetRequiredService<HandlerLog>().Entries);
    }
    // #endregion test-sequential-failure

    [Fact]
    public async Task The_default_strategy_can_be_changed_for_events_without_the_attribute()
    {
        await using var host = await StartAsync(o => o.DefaultPublishStrategy = PublishStrategy.Parallel);

        await Assert.ThrowsAsync<AggregateException>(
            async () => await host.PublishAsync(new StockAdjusted("LAMP-01", -1), ct: Ct));

        Assert.Equal(["UpdateStockDashboard"], host.Services.GetRequiredService<HandlerLog>().Entries);
    }

    // #region test-restricted
    [Fact]
    public async Task Access_on_an_event_decides_who_may_publish_it()
    {
        await using var host = await StartAsync();

        var user = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.PublishAsync(new RefundIssued(Guid.NewGuid(), 20m), TestCaller.User("customer-1"), Ct));
        Assert.Equal("caller-kind-not-allowed", user.Problem.Code);
        Assert.Empty(host.Services.GetRequiredService<HandlerLog>().Entries);

        await host.PublishAsync(new RefundIssued(Guid.NewGuid(), 20m), TestCaller.Service("payments"), Ct);
        Assert.Equal(["NotifyCustomerOfRefund"], host.Services.GetRequiredService<HandlerLog>().Entries);
    }
    // #endregion test-restricted

    // #region test-no-handlers
    [Fact]
    public async Task Publishing_an_event_nobody_handles_is_valid_but_still_needs_a_caller()
    {
        await using var host = await StartAsync();
        await host.PublishAsync(new ProductViewed("LAMP-01"), ct: Ct);

        await using var provider = new ServiceCollection().AddSinew().AddDocSamplesModule().BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await dispatcher.PublishAsync(new ProductViewed("LAMP-01"), Ct));
        Assert.Equal("no-caller-context", failure.Problem.Code);
    }
    // #endregion test-no-handlers

    // #region test-handler-unit
    [Fact]
    public async Task RecalculateCartTotals_publishes_CartTotalsChanged()
    {
        var dispatcher = new FakeDispatcher();
        var handler = new RecalculateCartTotals(new CartTotals(), new HandlerLog(), dispatcher);

        await handler.HandleAsync(new CartItemAdded(Guid.NewGuid(), "LAMP-01", 3), Ct);

        Assert.Equal(30m, dispatcher.Published.OfType<CartTotalsChanged>().Single().Total);
    }
    // #endregion test-handler-unit
}
