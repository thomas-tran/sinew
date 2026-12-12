using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

[Collection(ProcessWideInstruments.Name)]
public class TelemetryTests
{
    private const string ProbeRoute = "Sinew.Tests.Shop.MeasureStockLevel";
    private const string ExplodingRoute = "Sinew.Tests.Shop.ExplodeOnPurpose";

    [Fact]
    public async Task Send_records_one_activity_per_dispatch_tagged_with_route_and_outcome()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();

        await harness.Send(new MeasureStockLevel("SKU-1"));

        var activity = Assert.Single(listener.Activities, a => IsRoute(a, ProbeRoute, "success"));
        Assert.Equal("dispatch " + ProbeRoute, activity.OperationName);
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
    }

    [Fact]
    public async Task StreamAsync_records_its_activity_when_the_stream_ends_not_when_it_starts()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();
        const string route = "Sinew.Tests.Shop.MeasureStockFeed";

        var stream = harness.Dispatcher.StreamAsync(new MeasureStockFeed("SKU-1"), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(listener.Activities, a => IsRoute(a, route, "success"));

        await foreach (var _ in stream.WithCancellation(TestContext.Current.CancellationToken))
        {
        }

        Assert.Single(listener.Activities, a => IsRoute(a, route, "success"));
    }

    [Fact]
    public async Task StreamAsync_abandoned_early_is_tagged_cancelled_and_is_not_an_error()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();
        const string route = "Sinew.Tests.Shop.MeasureStockFeed";

        await foreach (var _ in harness.Dispatcher.StreamAsync(new MeasureStockFeed("SKU-1"), TestContext.Current.CancellationToken).WithCancellation(TestContext.Current.CancellationToken))
        {
            break;
        }

        var activity = Assert.Single(listener.Activities, a => IsRoute(a, route, "cancelled"));
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
        Assert.Contains(listener.Measurements, m => m.Route == route && m.Outcome == "cancelled");
        Assert.DoesNotContain(listener.Measurements, m => m.Route == route && m.Outcome == "error");
    }

    [Fact]
    public async Task TrySend_when_the_handler_throws_marks_the_activity_as_an_error()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();

        var result = await harness.TrySend(new ExplodeOnPurpose());

        Assert.Equal(FailureKind.Error, result.Failure);
        var activity = Assert.Single(listener.Activities, a => IsRoute(a, ExplodingRoute, "error"));
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    [Fact]
    public async Task A_DispatchFailedException_thrown_by_a_validator_is_tagged_with_its_failure_kind_and_is_not_an_error()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();
        const string route = "Sinew.Tests.Shop.LookUpGhostStock";

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () => await harness.Send(new LookUpGhostStock("SKU-1")));

        Assert.Equal(FailureKind.NotFound, failure.Kind);
        var activity = Assert.Single(listener.Activities, a => IsRoute(a, route, "not_found"));
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
    }

    [Fact]
    public async Task Send_records_a_duration_measurement_with_the_same_route_and_outcome_tags_as_the_activity()
    {
        await using var harness = Harness.Create();
        await using var anonymous = Harness.WithoutCaller();
        using var listener = new Capture();

        await harness.Send(new MeasureStockLevel("SKU-1"));
        var denied = await anonymous.TrySend(new MeasureStockLevel("SKU-1"));

        Assert.Equal(FailureKind.Denied, denied.Failure);
        Assert.Contains(listener.Measurements, m => m.Route == ProbeRoute && m.Outcome == "success" && m.Seconds >= 0);
        Assert.Contains(listener.Measurements, m => m.Route == ProbeRoute && m.Outcome == "denied");
    }

    [Fact]
    public async Task Send_with_a_cancelled_token_is_tagged_cancelled_and_is_not_an_error()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await harness.Dispatcher.SendAsync(new MeasureStockLevel("SKU-1"), cancelled.Token));

        var activity = Assert.Single(listener.Activities, a => IsRoute(a, ProbeRoute, "cancelled"));
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
        Assert.Contains(listener.Measurements, m => m.Route == ProbeRoute && m.Outcome == "cancelled");
    }

    [Fact]
    public async Task Send_to_a_message_with_no_route_is_counted_as_not_found()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();
        var route = typeof(UnroutedQuery).FullName;

        var result = await harness.TrySend(new UnroutedQuery());

        Assert.Equal(FailureKind.NotFound, result.Failure);
        Assert.Contains(listener.Measurements, m => m.Route == route && m.Outcome == "not_found");
    }

    [Fact]
    public async Task Send_without_listeners_still_returns_the_result()
    {
        await using var harness = Harness.Create();

        var level = await harness.Send(new MeasureStockLevel("SKU-1"));

        Assert.Equal(1, level);
    }

    private sealed record UnroutedQuery : IQuery<string>;

    // Listeners are process-wide, so tests in other collections may add activities of the same route.
    private static bool IsRoute(Activity activity, string route, string outcome) =>
        (string?)activity.GetTagItem("sinew.route") == route && (string?)activity.GetTagItem("sinew.outcome") == outcome;

    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters = new();

        public Capture()
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Sinew",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Activities.Enqueue,
            };
            ActivitySource.AddActivityListener(_activities);

            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Sinew" && instrument.Name == "sinew.dispatch.duration")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                string? route = null;
                string? outcome = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "sinew.route")
                    {
                        route = tag.Value as string;
                    }
                    else if (tag.Key == "sinew.outcome")
                    {
                        outcome = tag.Value as string;
                    }
                }

                Measurements.Enqueue(new Measurement(route, outcome, value));
            });
            _meters.Start();
        }

        public ConcurrentQueue<Activity> Activities { get; } = new();

        public ConcurrentQueue<Measurement> Measurements { get; } = new();

        public void Dispose()
        {
            _activities.Dispose();
            _meters.Dispose();
        }
    }

    private readonly record struct Measurement(string? Route, string? Outcome, double Seconds);
}
