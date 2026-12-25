using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;

namespace Sinew.Infrastructure;

/// <summary>Traces and metrics for dispatch. Creates nothing unless a listener is attached.</summary>
internal sealed class SinewTelemetry : IDisposable
{
    public const string Name = "Sinew";

    // The same tag names on activities and metrics, so a trace and a dashboard can be joined on them.
    private const string RouteTag = "sinew.route";
    private const string OutcomeTag = "sinew.outcome";

    private static readonly ActivitySource Source = new(Name);

    /// <summary>The one <c>Sinew</c> activity source. The messaging package starts its spans on it, so a listener subscribes once.</summary>
    internal static ActivitySource ActivitySource => Source;

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _denied;

    public SinewTelemetry(IMeterFactory? meterFactory = null)
    {
        _ownsMeter = meterFactory is null;
        _meter = meterFactory?.Create(Name) ?? new Meter(Name);
        _duration = _meter.CreateHistogram<double>("sinew.dispatch.duration", unit: "s", description: "Duration of a dispatch.");
        _denied = _meter.CreateCounter<long>("sinew.access.denied", unit: "{denial}", description: "Callers refused access.");
    }

    public Observation Begin(RouteDescriptor route)
    {
        var activity = Source.HasListeners() ? Source.StartActivity(route.ActivityName) : null;
        var started = _duration.Enabled ? Stopwatch.GetTimestamp() : 0;
        return new Observation(activity, started);
    }

    public void End(in Observation observation, RouteDescriptor route, string outcome)
    {
        if (observation.Started != 0)
        {
            RecordDuration(Stopwatch.GetElapsedTime(observation.Started).TotalSeconds, route.Id, outcome);
        }

        if (observation.Activity is { } activity)
        {
            activity.SetTag(RouteTag, route.Id);
            activity.SetTag(OutcomeTag, outcome);
            if (outcome == Outcomes.Error)
            {
                activity.SetStatus(ActivityStatusCode.Error);
            }

            activity.Dispose();
        }
    }

    /// <summary>Counts a refused caller. Both tags are fixed by the code: the route and a reason code.</summary>
    public void RecordDenied(string route, string reason) =>
        _denied.Add(1, new KeyValuePair<string, object?>(RouteTag, route), new KeyValuePair<string, object?>("sinew.reason", reason));

    /// <summary>Counts a dispatch that found no route. The route tag is the message type, which the code fixes, so it stays low cardinality.</summary>
    public void RecordNotFound(string messageType)
    {
        if (_duration.Enabled)
        {
            RecordDuration(0, messageType, Outcomes.For(FailureKind.NotFound));
        }
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }

    private void RecordDuration(double seconds, string route, string outcome) =>
        _duration.Record(
            seconds,
            new KeyValuePair<string, object?>(RouteTag, route),
            new KeyValuePair<string, object?>(OutcomeTag, outcome));

    public readonly record struct Observation(Activity? Activity, long Started);
}

/// <summary>The values of the <c>outcome</c> tag. Low cardinality by design.</summary>
internal static class Outcomes
{
    public const string Success = "success";
    public const string Error = "error";

    // The caller left; nothing failed, so it is neither an error status nor an expected failure kind.
    public const string Cancelled = "cancelled";

    private static string ForException(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested ? Cancelled : Error;

    /// <summary>The tag for an exception that ended a dispatch: an expected failure keeps its kind, a cancellation by the caller is not an error.</summary>
    public static string ForThrown(Exception exception, CancellationToken ct) =>
        exception is DispatchFailedException failed ? For(failed.Kind) : ForException(exception, ct);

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
