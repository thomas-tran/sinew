using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class AccessTests
{
    private static readonly Guid SomeCart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    [Fact]
    public async Task Send_without_a_caller_returns_Denied_even_on_internal_routes()
    {
        await using var harness = Harness.WithoutCaller();

        var result = await harness.TrySend(new GetProduct("SKU-1"));

        AssertDenied(result, "no-caller-context");
    }

    [Fact]
    public async Task Send_when_caller_kind_not_allowed_returns_Denied_and_skips_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.Workload(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Orders.Place")));

        var result = await harness.TrySend(new PlaceOrder(SomeCart, "Sydney"));

        AssertDenied(result, "caller-kind-not-allowed");
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Send_to_route_with_policy_and_no_evaluator_returns_Denied()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var result = await harness.TrySend(new PlaceOrder(SomeCart, "Sydney"));

        AssertDenied(result, "no-policy-evaluator");
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Send_when_policy_denies_returns_Denied_without_exposing_the_evaluator_reason()
    {
        await using var harness = Harness.Create(TestCallers.User(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator()));

        var result = await harness.TrySend(new PlaceOrder(SomeCart, "Sydney"));

        AssertDenied(result, "policy-denied");
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Send_when_policy_allows_runs_validation_then_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.User(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Orders.Place")));

        var receipt = await harness.Send(new PlaceOrder(SomeCart, "Sydney"));

        Assert.Equal(SomeCart, receipt.OrderId);
        Assert.Equal(["validator", "handler"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_to_internal_route_allows_every_caller_kind()
    {
        await using var harness = Harness.Create(TestCallers.Device());

        var product = await harness.Send(new GetProduct("SKU-1"));

        Assert.Equal("Kettle", product?.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_to_workload_only_route_allows_only_workloads(bool isWorkload)
    {
        await using var harness = Harness.Create(isWorkload ? TestCallers.Workload() : TestCallers.User());

        var result = await harness.TrySend(new SyncInventory("SKU-1"));

        Assert.Equal(isWorkload, result.IsSuccess);
        if (!isWorkload)
        {
            AssertDenied(result, "caller-kind-not-allowed");
        }
    }

    [Fact]
    public async Task Send_when_caller_deadline_has_passed_returns_Shed_and_skips_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.User(deadline: Harness.Epoch.AddSeconds(-1)));

        var result = await harness.TrySend(new GetProduct("SKU-1"));

        Assert.Equal(FailureKind.Shed, result.Failure);
        Assert.Equal("deadline-expired", result.Problem!.Code);
    }

    [Fact]
    public async Task Send_when_caller_deadline_is_in_the_future_runs_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.User(deadline: Harness.Epoch.AddMinutes(1)));

        var product = await harness.Send(new GetProduct("SKU-1"));

        Assert.NotNull(product);
    }

    [Fact]
    public async Task Send_when_resource_authorizer_allows_runs_the_handler_after_the_authorizer()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var status = await harness.Send(new GetOrderStatus(OwnOrdersOnly.OwnedOrder));

        Assert.Equal("packed", status);
        Assert.Equal(["authorizer", "handler"], harness.Log.Entries);
    }

    [Theory]
    [InlineData("forbidden", FailureKind.Denied, "resource-denied")]
    [InlineData("unknown", FailureKind.NotFound, "resource-not-found")]
    public async Task Send_when_resource_authorizer_refuses_fails_without_running_the_handler(string order, FailureKind kind, string code)
    {
        await using var harness = Harness.Create(TestCallers.User());
        var orderId = order == "forbidden" ? OwnOrdersOnly.ForbiddenOrder : Guid.Parse("00000000-0000-0000-0000-0000000000ff");

        var result = await harness.TrySend(new GetOrderStatus(orderId));

        Assert.Equal(kind, result.Failure);
        Assert.Equal(code, result.Problem!.Code);
        Assert.Equal(["authorizer"], harness.Log.Entries);
    }

    private static void AssertDenied<T>(DispatchResult<T> result, string code)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Denied, result.Failure);
        Assert.Equal(code, result.Problem!.Code);
    }
}
