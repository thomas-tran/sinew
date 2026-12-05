using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

[Collection(ProcessWideInstruments.Name)]
public class TelemetryTests
{
    private const string GetProductRoute = "Sinew.Tests.Shop.GetProduct";
    private const string ChargeCardRoute = "Sinew.Tests.Shop.Billing.ChargeCard";

    [Fact]
    public async Task Send_records_one_activity_per_dispatch_tagged_with_route_and_outcome()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();

        await harness.Send(new GetProduct("SKU-1"));

        var activity = Assert.Single(listener.Activities, a => IsRoute(a, GetProductRoute, "success"));
        Assert.Equal("dispatch " + GetProductRoute, activity.OperationName);
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
    }

    [Fact]
    public async Task TrySend_when_the_handler_throws_marks_the_activity_as_an_error()
    {
        await using var harness = Harness.Create();
        using var listener = new Capture();

        var result = await harness.TrySend(new Shop.Billing.ChargeCard("boom"));

        Assert.Equal(FailureKind.Error, result.Failure);
        var activity = Assert.Single(listener.Activities, a => IsRoute(a, ChargeCardRoute, "error"));
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    [Fact]
    public async Task Send_records_a_duration_measurement_with_route_and_outcome_tags()
    {
        await using var harness = Harness.Create();
        await using var anonymous = Harness.WithoutCaller();
        using var listener = new Capture();

        await harness.Send(new GetProduct("SKU-1"));
        var denied = await anonymous.TrySend(new GetProduct("SKU-1"));

        Assert.Equal(FailureKind.Denied, denied.Failure);
        Assert.Contains(listener.Measurements, m => m.Route == GetProductRoute && m.Outcome == "success" && m.Seconds >= 0);
        Assert.Contains(listener.Measurements, m => m.Route == GetProductRoute && m.Outcome == "denied");
    }

    [Fact]
    public async Task Send_without_listeners_still_returns_the_result()
    {
        await using var harness = Harness.Create();

        var product = await harness.Send(new GetProduct("SKU-1"));

        Assert.Equal("Kettle", product?.Name);
    }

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
                    if (tag.Key == "route")
                    {
                        route = tag.Value as string;
                    }
                    else if (tag.Key == "outcome")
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
