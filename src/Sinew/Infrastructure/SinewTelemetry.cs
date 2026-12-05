using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sinew.Infrastructure;

/// <summary>Traces and metrics for dispatch. Creates nothing unless a listener is attached.</summary>
internal sealed class SinewTelemetry : IDisposable
{
    public const string Name = "Sinew";

    private static readonly ActivitySource Source = new(Name);

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Histogram<double> _duration;

    public SinewTelemetry(IMeterFactory? meterFactory = null)
    {
        _ownsMeter = meterFactory is null;
        _meter = meterFactory?.Create(Name) ?? new Meter(Name);
        _duration = _meter.CreateHistogram<double>("sinew.dispatch.duration", unit: "s", description: "Duration of a dispatch.");
    }

    public Observation Begin(RouteDescriptor route)
    {
        var activity = Source.HasListeners() ? Source.StartActivity("dispatch " + route.Id) : null;
        var started = _duration.Enabled ? Stopwatch.GetTimestamp() : 0;
        return new Observation(activity, started);
    }

    public void End(in Observation observation, RouteDescriptor route, string outcome)
    {
        if (observation.Started != 0)
        {
            _duration.Record(
                Stopwatch.GetElapsedTime(observation.Started).TotalSeconds,
                new KeyValuePair<string, object?>("route", route.Id),
                new KeyValuePair<string, object?>("outcome", outcome));
        }

        if (observation.Activity is { } activity)
        {
            activity.SetTag("sinew.route", route.Id);
            activity.SetTag("sinew.outcome", outcome);
            if (outcome == Outcomes.Error)
            {
                activity.SetStatus(ActivityStatusCode.Error);
            }

            activity.Dispose();
        }
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }

    public readonly record struct Observation(Activity? Activity, long Started);
}

/// <summary>The values of the <c>outcome</c> tag. Low cardinality by design.</summary>
internal static class Outcomes
{
    public const string Success = "success";
    public const string Error = "error";

    public static string For(FailureKind? failure) => failure switch
    {
        null => Success,
        FailureKind.Shed => "shed",
        FailureKind.Denied => "denied",
        FailureKind.Invalid => "invalid",
        FailureKind.NotFound => "not_found",
        FailureKind.Conflict => "conflict",
        _ => Error,
    };
}
