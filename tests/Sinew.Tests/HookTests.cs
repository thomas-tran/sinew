using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class HookTests
{
    [Fact]
    public async Task Send_runs_before_handler_after_then_finally_hooks_in_order()
    {
        await using var harness = Harness.Create();

        var result = await harness.Send(new ShipOrder("o-1"));

        Assert.Equal("shipped:o-1", result);
        Assert.Equal(["before", "handler", "after:shipped:o-1", "finally:none"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_when_before_hook_stops_returns_its_result_without_the_handler_or_after_hooks()
    {
        await using var harness = Harness.Create();

        var result = await harness.Send(new ShipOrder("stop"));

        Assert.Equal("already-shipped", result);
        Assert.Equal(["before", "finally:none"], harness.Log.Entries);
    }

    [Theory]
    [InlineData("missing", FailureKind.NotFound, "Order does not exist.")]
    [InlineData("invalid", FailureKind.Invalid, "Order is not packed.")]
    [InlineData("forbidden", FailureKind.Denied, "Order belongs to someone else.")]
    public async Task Send_when_before_hook_fails_returns_that_failure_and_still_runs_finally_hooks_with_the_exception(string orderId, FailureKind kind, string detail)
    {
        await using var harness = Harness.Create();

        var result = await harness.TrySend(new ShipOrder(orderId));

        Assert.Equal(kind, result.Failure);
        Assert.Equal(detail, result.Problem!.Detail);
        Assert.Equal(["before", "finally:" + nameof(DispatchFailedException)], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_when_a_finally_hook_throws_keeps_the_result_and_logs_the_failure()
    {
        await using var harness = Harness.Create();

        var result = await harness.Send(new ShipOrder("o-1"));

        Assert.Equal("shipped:o-1", result);
        var logged = Assert.Single(harness.Logs.Entries, e => e.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(logged.Exception);
        Assert.Contains(nameof(ShipOrderFailingCleanup), logged.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_void_command_when_before_hook_stops_with_null_succeeds_without_the_handler()
    {
        await using var harness = Harness.Create();

        await harness.Send(new HoldShipment("already-held"));

        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Send_void_command_when_before_hook_continues_runs_the_handler()
    {
        await using var harness = Harness.Create();

        await harness.Send(new HoldShipment("o-1"));

        Assert.Equal(["hold-handler"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_when_the_caller_cancels_runs_finally_hooks_with_a_token_that_is_not_cancelled()
    {
        var signal = new CartSignal();
        await using var harness = Harness.Create(configure: services => services.AddSingleton(signal));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var dispatch = harness.Dispatcher.SendAsync(new AbandonCart("cart-1"), cancellation.Token).AsTask();
        await signal.Started;
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        Assert.Equal(["cleanup:cancelled-exception=True:token-cancelled=False"], harness.Log.Entries);
    }
}
