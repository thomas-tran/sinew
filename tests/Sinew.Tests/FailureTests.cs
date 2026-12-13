using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Sinew.Tests.Shop;
using Sinew.Tests.Shop.Billing;
using Sinew.Tests.Support;

namespace Sinew.Tests;

[Collection(ProcessWideInstruments.Name)]
public class FailureTests
{
    [Fact]
    public async Task Send_propagates_a_handler_exception_unchanged()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Send(new ChargeCard("boom")));

        Assert.Equal("Card processor is down.", failure.Message);
    }

    [Fact]
    public async Task TrySend_maps_a_handler_exception_to_Error_without_leaking_its_message_and_logs_it()
    {
        await using var harness = Harness.Create();

        var result = await harness.TrySend(new ChargeCard("boom"));

        Assert.Equal(FailureKind.Error, result.Failure);
        Assert.Equal("unhandled-exception", result.Problem!.Code);
        Assert.DoesNotContain("Card processor", result.Problem.Detail, StringComparison.Ordinal);
        Assert.Contains(harness.Logs.Entries, e => e.Level == LogLevel.Error && e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task TrySend_returns_a_DispatchFailedException_thrown_by_a_validator_as_the_expected_failure()
    {
        await using var harness = Harness.Create();

        var result = await harness.TrySend(new LookUpGhostStock("SKU-1"));

        Assert.Equal(FailureKind.NotFound, result.Failure);
        Assert.Equal("ghost-stock", result.Problem!.Code);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task TrySend_returns_a_DispatchFailedException_thrown_by_a_resource_authorizer_as_the_expected_failure()
    {
        await using var harness = Harness.Create();

        var result = await harness.TrySend(new LookUpGhostBin("SKU-1"));

        Assert.Equal(FailureKind.Conflict, result.Failure);
        Assert.Equal("ghost-bin", result.Problem!.Code);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task TrySend_never_maps_caller_cancellation_to_a_failure()
    {
        await using var harness = Harness.Create();
        using var cancellation = new CancellationTokenSource();

        var pending = harness.Dispatcher.TrySendAsync(new WaitForever(), cancellation.Token).AsTask();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Send_when_handlers_recurse_past_the_limit_fails_with_Error_naming_the_limit()
    {
        await using var harness = Harness.Create(options: o => o.MaxNestingDepth = 3);

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Send(new Recurse(0)));

        Assert.Equal(FailureKind.Error, failure.Kind);
        Assert.Equal("max-nesting-depth", failure.Problem.Code);
        Assert.Equal(["level:0", "level:1", "level:2"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_after_a_nesting_failure_works_because_the_depth_counter_is_restored()
    {
        await using var harness = Harness.Create(options: o => o.MaxNestingDepth = 3);
        await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Send(new Recurse(0)));

        var product = await harness.Send(new GetProduct("SKU-1"));

        Assert.NotNull(product);
    }

    [Fact]
    public void MaxNestingDepth_below_one_is_rejected()
    {
        var options = new SinewOptions();

        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxNestingDepth = 0);
    }
}
