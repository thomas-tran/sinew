using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Shop.Billing;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class PipelineTests
{
    private sealed record Unrouted : IQuery<string>;

    [Fact]
    public async Task Send_when_validation_fails_returns_Invalid_with_field_errors_and_skips_the_handler()
    {
        await using var harness = Harness.Create(TestCallers.User(), configure: Allow("Orders.Place"));

        var result = await harness.TrySend(new PlaceOrder(Guid.NewGuid(), City: " "));

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal(["City is required."], result.Problem!.Errors![nameof(PlaceOrder.City)]);
        Assert.Equal(["validator"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_runs_behaviors_in_Order_around_the_handler()
    {
        await using var harness = Harness.Create();

        var result = await harness.Send(new RefundOrder("o-1"));

        Assert.Equal("refunded:o-1", result);
        Assert.Equal(["outer:before", "inner:before", "handler", "inner:after", "outer:after"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_applies_assembly_behavior_to_commands_with_a_result_in_its_namespace()
    {
        await using var harness = Harness.Create();

        var result = await harness.Send(new ChargeCard("tok"));

        Assert.Equal("charged:tok", result);
        Assert.Equal(["result-only", "handler"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_skips_assembly_behavior_whose_constraints_the_message_does_not_satisfy()
    {
        await using var harness = Harness.Create();

        await harness.Send(new VoidCharge("tok"));

        Assert.Equal(["handler"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_command_without_result_completes()
    {
        await using var harness = Harness.Create();

        await harness.Send(new CancelOrder(Guid.NewGuid()));

        Assert.Equal(["cancel"], harness.Log.Entries);
    }

    [Fact]
    public async Task TrySend_command_without_result_returns_success()
    {
        await using var harness = Harness.Create();

        var result = await harness.TrySend(new CancelOrder(Guid.NewGuid()));

        Assert.True(result.IsSuccess);
        Assert.Null(result.Failure);
        Assert.Null(result.Problem);
    }

    [Fact]
    public async Task Send_message_without_a_route_throws_NotFound_that_names_the_message()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Send(new Unrouted()));

        Assert.Equal(FailureKind.NotFound, failure.Kind);
        Assert.Equal("route-not-found", failure.Problem.Code);
        Assert.Contains(nameof(Unrouted), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_expected_failure_throws_DispatchFailedException_with_the_same_kind_as_TrySend()
    {
        await using var harness = Harness.WithoutCaller();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Send(new GetProduct("SKU-1")));

        Assert.Equal(FailureKind.Denied, failure.Kind);
        Assert.Equal(StatusOf(FailureKind.Denied), failure.Problem.Status);
    }

    [Theory]
    [InlineData(FailureKind.Shed, 429)]
    [InlineData(FailureKind.Denied, 403)]
    [InlineData(FailureKind.Invalid, 400)]
    [InlineData(FailureKind.NotFound, 404)]
    [InlineData(FailureKind.Conflict, 409)]
    [InlineData(FailureKind.Error, 500)]
    public void Problem_status_matches_the_failure_kind(FailureKind kind, int status) =>
        Assert.Equal(status, StatusOf(kind));

    [Fact]
    public async Task Two_routes_for_one_message_fail_when_the_dispatcher_is_first_resolved()
    {
        await using var harness = Harness.Create(configure: s => s.AddSinewRoute(new DuplicatePingRoute()));

        var failure = Assert.Throws<InvalidOperationException>(() => harness.Services.GetRequiredService<IDispatcher>());

        Assert.Contains("Ping", failure.Message, StringComparison.Ordinal);
        Assert.Contains("DuplicatePingRoute", failure.Message, StringComparison.Ordinal);
    }

    private static Action<IServiceCollection> Allow(string policy) =>
        services => services.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator(policy));

    private static int StatusOf(FailureKind kind) => new DispatchProblem(kind, "code").Status;

    private sealed class DuplicatePingRoute : Route<Ping, string>
    {
        public DuplicatePingRoute()
            : base(new RouteDescriptor("duplicate", RouteKind.Query))
        {
        }

        public override ValueTask<string> InvokeStage(int stage, Ping message, DispatchScope scope, CancellationToken ct) =>
            new("duplicate");
    }
}
