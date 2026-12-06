using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class MiddlewareTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValueTask<TestHost> StartAsync(FakeTimeProvider? clock = null, Action<FraudRules>? rules = null) =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s =>
            {
                s.AddSingleton<PipelineTrace>();
                s.AddSingleton<TimingLog>();
                s.AddSingleton<OrderBook>();
                s.AddSingleton<AuditLog>();
                s.AddSingleton<CourierOutcomes>();
                s.AddSingleton<ResponseCacheStore>();
                s.AddSingleton<Catalogue>();
                var fraud = new FraudRules();
                rules?.Invoke(fraud);
                s.AddSingleton(fraud);
                if (clock is not null)
                {
                    s.AddSingleton<TimeProvider>(clock);
                }
            });

    // #region test-behavior-order
    [Fact]
    public async Task Behaviors_run_in_ascending_Order_with_the_lowest_outermost()
    {
        await using var host = await StartAsync();

        await host.SendAsync(new PlaceOrder(Guid.NewGuid(), 120m), TestCaller.Tenant("acme"), Ct);

        Assert.Equal(
            ["timing:enter", "tenant-audit:enter:acme", "fraud-check", "tenant-audit:exit", "timing:exit"],
            host.Services.GetRequiredService<PipelineTrace>().Entries);
    }
    // #endregion test-behavior-order

    [Fact]
    public async Task A_behavior_can_refuse_the_dispatch_and_the_handler_and_after_hook_never_run()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder(Guid.NewGuid(), 9_000m), TestCaller.User("customer-1"), Ct);

        Assert.Equal(FailureKind.Denied, result.Failure);
        Assert.Equal("fraud-suspected", result.Problem!.Code);
        Assert.Empty(host.Services.GetRequiredService<AuditLog>().Entries);
    }

    [Fact]
    public async Task What_a_behavior_does_can_depend_on_runtime_state()
    {
        await using var host = await StartAsync(rules: r => r.Enabled = false);

        var receipt = await host.SendAsync(new PlaceOrder(Guid.NewGuid(), 9_000m), ct: Ct);

        Assert.Equal(9_000m, receipt.Total);
    }

    [Fact]
    public async Task The_global_timing_behavior_wraps_every_route_in_the_namespace()
    {
        await using var host = await StartAsync();

        await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct);
        await host.SendAsync(new PlaceOrder(Guid.NewGuid(), 10m), ct: Ct);

        var names = host.Services.GetRequiredService<TimingLog>().Entries.Select(e => e.Message).Order().ToArray();
        Assert.Equal(["GetProduct", "PlaceOrder"], names);
    }

    // #region test-cache
    [Fact]
    public async Task A_cacheable_query_is_answered_from_the_cache_until_it_expires()
    {
        var clock = new FakeTimeProvider();
        await using var host = await StartAsync(clock);
        var catalogue = host.Services.GetRequiredService<Catalogue>();

        await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct);
        await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct);
        Assert.Equal(1, catalogue.Reads);

        clock.Advance(TimeSpan.FromMinutes(6));
        await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct);
        Assert.Equal(2, catalogue.Reads);
    }
    // #endregion test-cache

    [Fact]
    public async Task A_before_hook_stops_cancelling_a_shipped_order()
    {
        await using var host = await StartAsync();
        var orderId = Guid.NewGuid();
        host.Services.GetRequiredService<OrderBook>().Set(orderId, OrderStatus.Shipped);

        var result = await host.TrySendAsync(new CancelOrder(orderId), ct: Ct);

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal(0, host.Services.GetRequiredService<OrderBook>().Cancellations);
    }

    [Fact]
    public async Task A_before_hook_reports_NotFound_for_an_unknown_order()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new CancelOrder(Guid.NewGuid()), ct: Ct);

        Assert.Equal(FailureKind.NotFound, result.Failure);
    }

    // #region test-stop
    [Fact]
    public async Task Stop_succeeds_without_running_the_handler_when_the_order_is_already_cancelled()
    {
        await using var host = await StartAsync();
        var orders = host.Services.GetRequiredService<OrderBook>();
        var orderId = Guid.NewGuid();
        orders.Set(orderId, OrderStatus.Placed);

        await host.SendAsync(new CancelOrder(orderId), ct: Ct);
        await host.SendAsync(new CancelOrder(orderId), ct: Ct);

        Assert.Equal(1, orders.Cancellations);
    }
    // #endregion test-stop

    [Fact]
    public async Task An_after_hook_sees_the_result_and_the_caller()
    {
        await using var host = await StartAsync();

        var receipt = await host.SendAsync(new PlaceOrder(Guid.NewGuid(), 10m), TestCaller.User("customer-1"), Ct);

        var entry = Assert.Single(host.Services.GetRequiredService<AuditLog>().Entries);
        Assert.Equal(new AuditEntry("PlaceOrder", receipt.OrderId, "customer-1"), entry);
    }

    [Fact]
    public async Task A_finally_hook_runs_after_success_and_after_failure()
    {
        await using var host = await StartAsync();

        await host.SendAsync(new BookCourier(Guid.NewGuid(), "dhl"), ct: Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await host.SendAsync(new BookCourier(Guid.NewGuid(), "offline"), ct: Ct));

        Assert.Equal(["dhl:ok", "offline:InvalidOperationException"], host.Services.GetRequiredService<CourierOutcomes>().Entries);
    }
}
