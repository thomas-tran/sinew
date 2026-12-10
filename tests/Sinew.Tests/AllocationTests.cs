using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

// The measured loops pass CancellationToken.None: reading the test context per call would be measured too.
#pragma warning disable xUnit1051

namespace Sinew.Tests;

/// <summary>
/// The synchronous dispatch path must allocate nothing once the scope is warm. Release only: Debug builds
/// and tiered JIT warm-up add allocations that say nothing about the shipped code. Shares a collection with the
/// telemetry tests because an attached listener makes recording allocate.
/// </summary>
[Collection(ProcessWideInstruments.Name)]
public class AllocationTests
{
    private const int Warmup = 2_000;
    private const int Iterations = 20_000;
    private const int Rounds = 3;

    public static bool IsDebugBuild =>
#if DEBUG
        true;
#else
        false;
#endif

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task Send_on_a_warm_internal_route_allocates_nothing()
    {
        await using var harness = Harness.Create();
        var ping = new Ping();

        var allocated = await MeasureAsync(async () => await harness.Dispatcher.SendAsync(ping, CancellationToken.None));

        Assert.Equal(0, allocated);
    }

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task Send_on_a_warm_route_with_two_behaviors_allocates_nothing()
    {
        await using var harness = Harness.Create();
        var pong = new Pong();

        var allocated = await MeasureAsync(async () => await harness.Dispatcher.SendAsync(pong, CancellationToken.None));

        Assert.Equal(0, allocated);
    }

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task Send_on_a_warm_route_with_three_behaviors_allocates_nothing()
    {
        await using var harness = Harness.Create();
        var pong = new TriplePong();

        var allocated = await MeasureAsync(async () => await harness.Dispatcher.SendAsync(pong, CancellationToken.None));

        Assert.Equal(0, allocated);
    }

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task Send_on_a_warm_route_with_a_singleton_handler_allocates_nothing()
    {
        await using var harness = Harness.Create();
        var query = new WhoHandlesSingleton();

        var allocated = await MeasureAsync(async () => await harness.Dispatcher.SendAsync(query, CancellationToken.None));

        Assert.Equal(0, allocated);
    }

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task TrySend_on_a_warm_internal_route_allocates_nothing()
    {
        await using var harness = Harness.Create();
        var ping = new Ping();

        var allocated = await MeasureAsync(async () => await harness.Dispatcher.TrySendAsync(ping, CancellationToken.None));

        Assert.Equal(0, allocated);
    }

    [Fact(Skip = "Allocation gates run in Release only.", SkipWhen = nameof(IsDebugBuild))]
    public async Task Denied_TrySend_allocates_nothing_until_the_problem_is_read()
    {
        await using var harness = Harness.WithoutCaller();
        var ping = new Ping();

        var allocated = await MeasureAsync(async () =>
        {
            var result = await harness.Dispatcher.TrySendAsync(ping, CancellationToken.None);
            if (result.IsSuccess)
            {
                throw new InvalidOperationException("The route should have denied the call.");
            }
        });

        Assert.Equal(0, allocated);
    }

    // The least of several rounds: an allocation made by every call, or by every hundredth call, shows in each round, while a
    // one-off by the runtime (12 KB once in 20,000 calls was seen on a Windows runner) shows in one round only.
    private static async Task<long> MeasureAsync(Func<ValueTask> dispatch)
    {
        for (var i = 0; i < Warmup; i++)
        {
            await dispatch();
        }

        var least = long.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                await dispatch();
            }

            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return least;
    }
}

/// <summary>Meters and activity sources are process-wide, so tests that attach listeners must not overlap with gates.</summary>
internal static class ProcessWideInstruments
{
    public const string Name = "process-wide instruments";
}
