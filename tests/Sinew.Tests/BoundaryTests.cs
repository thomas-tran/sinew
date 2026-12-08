using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>Edges of the access, nesting, cancellation and event rules that a normal call never reaches.</summary>
public class BoundaryTests
{
    [Fact]
    public async Task A_validator_written_for_an_interface_applies_to_messages_that_implement_it()
    {
        await using var harness = Harness.Create(TestCallers.User("c-1"));

        var result = await harness.TrySend(new GetCustomerNote(" "));

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task A_resource_authorizer_written_for_an_interface_applies_to_messages_that_implement_it()
    {
        await using var harness = Harness.Create(TestCallers.User("c-1"));

        var own = await harness.TrySend(new GetCustomerPreferences("c-1"));
        var foreign = await harness.TrySend(new GetCustomerPreferences("c-2"));

        Assert.True(own.IsSuccess);
        Assert.Equal(FailureKind.Denied, foreign.Failure);
        Assert.Equal("resource-denied", foreign.Problem!.Code);
        Assert.Equal(["handler"], harness.Log.Entries);
    }

    [Fact]
    public async Task A_caller_kind_outside_the_defined_values_is_denied()
    {
        // (CallerKind)32 wraps to the User bit when shifted as an int; it must not be mistaken for a user.
        await using var harness = Harness.Create(new UnknownKindCaller(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Orders.Place")));

        var result = await harness.TrySend(new PlaceOrder(Guid.NewGuid(), "Sydney"));

        Assert.Equal(FailureKind.Denied, result.Failure);
        Assert.Equal("caller-kind-not-allowed", result.Problem!.Code);
    }

    [Fact]
    public void Set_with_the_same_identity_but_different_claims_throws_and_keeps_the_first_caller()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>();
        accessor.Set(CallerContext.Create(CallerKind.User, "test", userId: "user-1"));

        Assert.Throws<InvalidOperationException>(() =>
            accessor.Set(CallerContext.Create(CallerKind.User, "test", userId: "user-1", claims: [new Claim("role", "admin")])));
        Assert.Empty(accessor.Current.Claims);
    }

    [Fact]
    public async Task Send_with_a_token_that_is_already_cancelled_does_not_run_the_handler()
    {
        await using var harness = Harness.Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await harness.Dispatcher.SendAsync(new Ping(), cts.Token));
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Parallel_event_handlers_that_republish_stop_at_the_nesting_limit()
    {
        await using var harness = Harness.Create(options: o => o.MaxNestingDepth = 3);

        await Assert.ThrowsAnyAsync<Exception>(async () => await harness.Publish(new Echo(0)));

        Assert.Equal(["echo:0", "echo:1", "echo:2"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_reaches_the_handlers_of_every_module_registered_for_the_event()
    {
        await using var harness = Harness.Create(configure: s => s
            .AddSinewEventRoute(new ModuleARoute())
            .AddSinewEventRoute(new ModuleBRoute())
            .AddSinewEventRoute(new ModuleARoute()));

        await harness.Publish(new ProductViewed("SKU-1"));

        Assert.Equal(["module-a", "module-b"], harness.Log.Entries);
    }

    private sealed class UnknownKindCaller : ICallerContext
    {
        public CallerKind Kind => (CallerKind)32;

        public string? UserId => "user-1";

        public string? ServiceId => null;

        public string? Tenant => null;

        public DateTimeOffset? Deadline => null;

        public string? ActingFor => null;

        public IReadOnlyList<Claim> Claims => [];
    }

    // Stands in for the route a second module would generate for the same event.
    private abstract class ModuleRoute(string name) : EventRoute<ProductViewed>("Shop.ProductViewed", null, AccessLevel.Internal, null, CallerKinds.None)
    {
        protected override int HandlerCount => 1;

        protected override ValueTask InvokeHandlerAsync(int index, ProductViewed evt, IServiceProvider services, CancellationToken ct)
        {
            services.GetRequiredService<CallLog>().Add(name);
            return default;
        }
    }

    private sealed class ModuleARoute() : ModuleRoute("module-a");

    private sealed class ModuleBRoute() : ModuleRoute("module-b");
}
