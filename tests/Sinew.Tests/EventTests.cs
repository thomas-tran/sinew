using System;
using System.Linq;
using System.Threading.Tasks;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class EventTests
{
    [Fact]
    public async Task Publish_runs_handlers_sequentially_in_full_type_name_order()
    {
        await using var harness = Harness.Create();

        await harness.Publish(new OrderPlaced(Guid.NewGuid()));

        Assert.Equal(["email", "reserve-stock"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_event_without_handlers_is_a_no_op()
    {
        await using var harness = Harness.Create();

        await harness.Publish(new ProductViewed("SKU-1"));

        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_delivers_a_derived_event_to_handlers_of_its_interface()
    {
        await using var harness = Harness.Create();

        await harness.Publish(new OrderCancelled(Guid.NewGuid()));

        Assert.Equal(["audit-order-event:OrderCancelled"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_routes_by_runtime_type_when_the_static_type_is_an_interface()
    {
        await using var harness = Harness.Create();

        await harness.Publish<IOrderEvent>(new OrderCancelled(Guid.NewGuid()));

        Assert.Equal(["audit-order-event:OrderCancelled"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_with_Parallel_strategy_runs_every_handler_in_its_own_scope_with_the_caller_copied()
    {
        await using var harness = Harness.Create(TestCallers.User("buyer-7"));

        await harness.Publish(new StockChanged("SKU-1"));

        Assert.Equal(["price-cache", "search-index:buyer-7"], harness.Log.Entries.Order().ToArray());
    }

    [Fact]
    public async Task Publish_with_Sequential_strategy_stops_at_the_first_failure()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Publish(new PriceChanged("SKU-1")));

        Assert.Equal("A failed", failure.Message);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_with_Parallel_default_runs_all_handlers_and_aggregates_failures()
    {
        await using var harness = Harness.Create(options: o => o.DefaultPublishStrategy = PublishStrategy.Parallel);

        var failure = await Assert.ThrowsAsync<AggregateException>(async () => await harness.Publish(new PriceChanged("SKU-1")));

        Assert.Equal("A failed", Assert.Single(failure.InnerExceptions).Message);
        Assert.Equal(["price-b"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_without_a_caller_throws_Denied()
    {
        await using var harness = Harness.WithoutCaller();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Publish(new OrderPlaced(Guid.NewGuid())));

        Assert.Equal(FailureKind.Denied, failure.Kind);
    }
}
