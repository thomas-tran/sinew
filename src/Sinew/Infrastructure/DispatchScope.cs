using System;
using System.ComponentModel;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sinew.Infrastructure;

/// <summary>Everything a route needs from the DI scope it runs in. One per scope; created by the dispatcher.</summary>
/// <remarks>Public because generated routes take it as a parameter; hidden from IntelliSense because only the dispatcher creates it.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DispatchScope
{
    private readonly ILogger _logger;
    private int _depth;

    internal DispatchScope(
        IServiceProvider services,
        ICallerContextAccessor accessor,
        SinewOptions options,
        TimeProvider time,
        SinewTelemetry telemetry,
        IAccessPolicyEvaluator? policyEvaluator,
        ILogger logger,
        int initialDepth)
    {
        _depth = initialDepth;
        Services = services;
        Accessor = accessor;
        Options = options;
        Time = time;
        Telemetry = telemetry;
        PolicyEvaluator = policyEvaluator;
        _logger = logger;
    }

    /// <summary>The services of the scope the dispatch runs in.</summary>
    public IServiceProvider Services { get; }

    internal ICallerContextAccessor Accessor { get; }

    internal SinewOptions Options { get; }

    internal TimeProvider Time { get; }

    internal SinewTelemetry Telemetry { get; }

    internal IAccessPolicyEvaluator? PolicyEvaluator { get; }

    /// <summary>
    /// Nesting depth of dispatches running in this scope. It counts every dispatch in flight in the scope, so
    /// concurrent dispatches in one scope count towards <see cref="SinewOptions.MaxNestingDepth"/> together.
    /// </summary>
    internal int Depth => Volatile.Read(ref _depth);

    /// <summary>Resolves a handler, behavior or hook from the scope. Called by generated code.</summary>
    /// <typeparam name="T">The concrete type registered by the module.</typeparam>
    public T GetRequiredService<T>()
        where T : notnull =>
        Services.GetRequiredService<T>();

    /// <summary>Logs a failing finally hook without masking the exception that ended the dispatch.</summary>
    /// <param name="route">The route ID.</param>
    /// <param name="hook">The hook type name.</param>
    /// <param name="exception">What the hook threw.</param>
    public void ReportFinallyHookFailure(string route, string hook, Exception exception) =>
        _logger.FinallyHookFailed(route, hook, exception);

    internal void ReportUnhandledException(string route, Exception exception) =>
        _logger.HandlerFailed(route, exception);

    /// <summary>
    /// Leaves a trace of a refused caller: a warning and a count. The log names the kind of caller and never its ID, which is personal
    /// data; the trace the entry belongs to leads to the request.
    /// </summary>
    internal void ReportDenied(string route, string reason)
    {
        Telemetry.RecordDenied(route, reason);
        _logger.AccessDenied(route, Accessor.HasCaller ? Accessor.Current.Kind.ToString() : "missing", reason);
    }

    internal void EnterDispatch() => Interlocked.Increment(ref _depth);

    internal void ExitDispatch() => Interlocked.Decrement(ref _depth);
}

/// <summary>
/// Carries the nesting depth into a child DI scope, so a handler running in a parallel event fan-out
/// still counts against the depth limit of the dispatch that started it.
/// </summary>
internal sealed class NestingDepthSeed
{
    public int Value { get; set; }
}
