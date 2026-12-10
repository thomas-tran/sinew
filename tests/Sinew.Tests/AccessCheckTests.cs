using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>The access steps of a dispatch on their own, as the HTTP endpoint runs them before it answers from an idempotency receipt.</summary>
public class AccessCheckTests
{
    private static readonly Guid SomeCart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static ValueTask<DispatchProblem?> CheckAsync(Harness harness, IMessage message) =>
        harness.Services.GetRequiredService<IAccessCheck>().CheckAccessAsync(message, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Check_without_a_caller_is_denied()
    {
        await using var harness = Harness.WithoutCaller();

        var problem = await CheckAsync(harness, new GetProduct("SKU-1"));

        Assert.Equal("no-caller-context", problem?.Code);
    }

    [Fact]
    public async Task Check_runs_the_policy_and_denies_when_it_refuses()
    {
        await using var harness = Harness.Create(TestCallers.User(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator()));

        var problem = await CheckAsync(harness, new PlaceOrder(SomeCart, "Sydney"));

        Assert.Equal("policy-denied", problem?.Code);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Check_runs_the_resource_authorizer_but_not_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var denied = await CheckAsync(harness, new GetOrderStatus(OwnOrdersOnly.ForbiddenOrder));
        var allowed = await CheckAsync(harness, new GetOrderStatus(OwnOrdersOnly.OwnedOrder));

        Assert.Equal("resource-denied", denied?.Code);
        Assert.Null(allowed);
        Assert.Equal(["authorizer", "authorizer"], harness.Log.Entries);
    }

    [Fact]
    public async Task Check_does_not_validate_the_message()
    {
        await using var harness = Harness.Create(TestCallers.User(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Orders.Place")));

        var problem = await CheckAsync(harness, new PlaceOrder(SomeCart, City: ""));

        Assert.Null(problem);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Check_for_a_message_with_no_route_is_not_found()
    {
        await using var harness = Harness.Create(TestCallers.User());

        var problem = await CheckAsync(harness, new Unrouted());

        Assert.Equal(FailureKind.NotFound, problem?.Kind);
    }

    private sealed record Unrouted : ICommand;
}
