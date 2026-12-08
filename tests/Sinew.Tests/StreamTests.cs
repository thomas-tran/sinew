using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class StreamTests
{
    private sealed record UnroutedStream : IStreamQuery<int>;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<T>> Drain<T>(IAsyncEnumerable<T> stream, CancellationToken ct)
    {
        var items = new List<T>();
        await foreach (var item in stream.WithCancellation(ct))
        {
            items.Add(item);
        }

        return items;
    }

    [Fact]
    public async Task StreamAsync_runs_nothing_until_the_caller_starts_enumerating()
    {
        await using var harness = Harness.Create();

        var stream = harness.Dispatcher.StreamAsync(new WatchStock("sku-1", 3), Ct);

        Assert.Empty(harness.Log.Entries);
        Assert.Equal([1, 2, 3], await Drain(stream, Ct));
    }

    [Fact]
    public async Task StreamAsync_runs_the_before_hook_once_then_the_handler_then_the_finally_hook()
    {
        await using var harness = Harness.Create();

        await Drain(harness.Dispatcher.StreamAsync(new WatchStock("sku-1", 2), Ct), Ct);

        Assert.Equal(["before", "handler:start", "handler:end", "finally:none"], harness.Log.Entries);
    }

    [Fact]
    public async Task Abandoning_the_stream_early_still_ends_the_handler_and_runs_the_finally_hook()
    {
        await using var harness = Harness.Create();

        await foreach (var item in harness.Dispatcher.StreamAsync(new WatchStock("sku-1", 10), Ct).WithCancellation(Ct))
        {
            Assert.Equal(1, item);
            break;
        }

        Assert.Equal(["before", "handler:start", "handler:end", "finally:none"], harness.Log.Entries);
    }

    [Fact]
    public async Task A_handler_that_throws_midway_propagates_after_the_items_already_sent_and_the_finally_hook_sees_it()
    {
        await using var harness = Harness.Create();
        var received = new List<int>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var item in harness.Dispatcher.StreamAsync(new WatchStock("explode", 5), Ct).WithCancellation(Ct))
            {
                received.Add(item);
            }
        });

        Assert.Equal("feed broke", error.Message);
        Assert.Equal([1], received);
        Assert.Contains("finally:InvalidOperationException", harness.Log.Entries);
    }

    [Fact]
    public async Task Cancelling_the_token_mid_stream_stops_it_with_OperationCanceledException()
    {
        await using var harness = Harness.Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in harness.Dispatcher.StreamAsync(new WatchStock("sku-1", 10), cts.Token).WithCancellation(cts.Token))
            {
                await cts.CancelAsync();
            }
        });

        Assert.Contains("finally:OperationCanceledException", harness.Log.Entries);
    }

    [Fact]
    public async Task A_stream_behavior_wraps_the_sequence_and_may_change_the_items()
    {
        await using var harness = Harness.Create();

        var items = await Drain(harness.Dispatcher.StreamAsync(new WatchStockDoubled(2), Ct), Ct);

        Assert.Equal([1, 1, 2, 2], items);
        Assert.Equal(["behavior:start", "behavior:end"], harness.Log.Entries);
    }

    [Fact]
    public async Task A_message_that_fails_validation_fails_on_the_first_item_without_starting_the_handler()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await Drain(harness.Dispatcher.StreamAsync(new WatchStock(string.Empty, 2), Ct), Ct));

        Assert.Equal(FailureKind.Invalid, failure.Kind);
        Assert.DoesNotContain("handler:start", harness.Log.Entries);
    }

    [Fact]
    public async Task A_before_hook_that_reports_not_found_ends_the_stream_before_it_starts()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await Drain(harness.Dispatcher.StreamAsync(new WatchStock("missing", 2), Ct), Ct));

        Assert.Equal(FailureKind.NotFound, failure.Kind);
        Assert.Equal(["before", "finally:DispatchFailedException"], harness.Log.Entries);
    }

    [Fact]
    public async Task Access_is_checked_once_before_the_first_item_and_fails_closed()
    {
        await using var anonymous = Harness.WithoutCaller();
        await using var wrongKind = Harness.Create(TestCallers.Service(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator()));
        await using var allowed = Harness.Create(TestCallers.User(), configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Stock.Watch")));

        var noCaller = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await Drain(anonymous.Dispatcher.StreamAsync(new WatchRestrictedStock(1), Ct), Ct));
        var denied = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await Drain(wrongKind.Dispatcher.StreamAsync(new WatchRestrictedStock(1), Ct), Ct));

        Assert.Equal("no-caller-context", noCaller.Problem.Code);
        Assert.Equal("caller-kind-not-allowed", denied.Problem.Code);
        Assert.Equal([1, 2], await Drain(allowed.Dispatcher.StreamAsync(new WatchRestrictedStock(2), Ct), Ct));
    }

    [Fact]
    public async Task A_stream_with_no_route_fails_with_route_not_found()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await Drain(harness.Dispatcher.StreamAsync(new UnroutedStream(), Ct), Ct));

        Assert.Equal("route-not-found", failure.Problem.Code);
    }

    [Fact]
    public async Task Streams_nest_like_other_dispatches_and_count_towards_the_depth_limit()
    {
        await using var harness = Harness.Create(options: o => o.MaxNestingDepth = 1);

        var items = await Drain(harness.Dispatcher.StreamAsync(new WatchStock("sku-1", 1), Ct), Ct);

        Assert.Equal([1], items);
    }
}
