using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task Publish_event_without_handlers_still_requires_a_caller()
    {
        await using var harness = Harness.WithoutCaller();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Publish(new ProductViewed("SKU-1")));

        Assert.Equal("no-caller-context", failure.Problem.Code);
    }

    [Fact]
    public async Task Publish_protected_event_denies_a_caller_kind_that_is_not_allowed()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Publish(new RefundIssued(Guid.NewGuid())));

        Assert.Equal("caller-kind-not-allowed", failure.Problem.Code);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_protected_event_runs_handlers_for_an_allowed_caller_kind()
    {
        await using var harness = Harness.Create(TestCallers.Service());

        await harness.Publish(new RefundIssued(Guid.NewGuid()));

        Assert.Equal(["refund-notice"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_protected_event_with_a_policy_and_no_evaluator_is_denied()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Publish(new RefundAudited(Guid.NewGuid())));

        Assert.Equal("no-policy-evaluator", failure.Problem.Code);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_protected_event_with_a_policy_runs_handlers_when_the_policy_allows()
    {
        await using var harness = Harness.Create(
            TestCallers.User(),
            configure: services => services.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Refunds.Publish")));

        await harness.Publish(new RefundAudited(Guid.NewGuid()));

        Assert.Equal(["refund-audit"], harness.Log.Entries);
    }
}
