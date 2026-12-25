using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>What the gate decided. A value, so the common outcome (<see cref="Allowed"/>) builds no failure.</summary>
internal enum Verdict
{
    Allowed = 0,

    // Admission: rejected before the dispatch counts as in flight.
    TooDeep,
    DeadlineExpired,

    NoCaller,
    CallerKindNotAllowed,
    NoPolicyEvaluator,

    /// <summary>Allowed so far; the policy evaluator still has to be awaited.</summary>
    PolicyRequired,
}

/// <summary>The checks every dispatch passes before any user code runs: admission, then access.</summary>
internal static class Gate
{
    /// <summary>Fails closed: too deep, an expired deadline, no caller, a wrong caller kind or a missing evaluator all reject.</summary>
    /// <remarks>Synchronous and allocation-free. Reads the caller once because every check needs it.</remarks>
    /// <exception cref="OperationCanceledException">The token is already cancelled; no work is started for a caller that has left.</exception>
    public static Verdict Evaluate(RouteDescriptor route, DispatchScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (scope.Depth >= scope.Options.MaxNestingDepth)
        {
            return Verdict.TooDeep;
        }

        var accessor = scope.Accessor;
        var caller = accessor.HasCaller ? accessor.Current : null;
        if (caller?.Deadline is { } deadline && deadline <= scope.Time.GetUtcNow())
        {
            return Verdict.DeadlineExpired;
        }

        if (caller is null)
        {
            return Verdict.NoCaller;
        }

        if (route.Access == AccessLevel.Internal)
        {
            return Verdict.Allowed;
        }

        if (!route.Callers.Includes(caller.Kind))
        {
            return Verdict.CallerKindNotAllowed;
        }

        if (route.Policy is null)
        {
            return Verdict.Allowed;
        }

        return scope.PolicyEvaluator is null ? Verdict.NoPolicyEvaluator : Verdict.PolicyRequired;
    }

    /// <summary>True for rejections that happen before the dispatch is counted as in flight.</summary>
    public static bool IsAdmissionRejection(this Verdict verdict) => verdict is Verdict.TooDeep or Verdict.DeadlineExpired;

    /// <summary>True when the verdict does not reject: the dispatch may go on, after the policy if one is required.</summary>
    public static bool Permits(this Verdict verdict) => verdict is Verdict.Allowed or Verdict.PolicyRequired;

    /// <summary>The failure for a rejecting verdict. A denial is also reported, see <see cref="DispatchScope.ReportDenied"/>.</summary>
    public static Failure FailureFor(Verdict verdict, RouteDescriptor route, DispatchScope scope) => Reported(Describe(verdict, route, scope), route.Id, scope);

    private static Failure Describe(Verdict verdict, RouteDescriptor route, DispatchScope scope) => verdict switch
    {
        Verdict.TooDeep => new Failure(
            FailureKind.Error,
            "max-nesting-depth",
            $"Handlers dispatched {scope.Options.MaxNestingDepth} levels deep. Look for a handler that dispatches itself, or raise SinewOptions.MaxNestingDepth."),
        Verdict.DeadlineExpired => new Failure(FailureKind.Shed, "deadline-expired", "The caller deadline has passed."),
        Verdict.NoCaller => NoCallerFailure,
        Verdict.CallerKindNotAllowed => Denied("caller-kind-not-allowed", $"{scope.Accessor.Current.Kind} callers may not call {route.Id}."),
        Verdict.NoPolicyEvaluator => Denied("no-policy-evaluator", $"{route.Id} requires policy '{route.Policy}' but no IAccessPolicyEvaluator is registered."),
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Only a rejecting verdict has a failure."),
    };

    /// <summary>Runs the policy that <see cref="Verdict.PolicyRequired"/> asked for. Null means the policy allowed the caller.</summary>
    public static async ValueTask<Failure?> EvaluatePolicyAsync(RouteDescriptor route, DispatchScope scope, CancellationToken ct)
    {
        // PolicyRequired is only returned for a route with a policy and a registered evaluator.
        var decision = await scope.PolicyEvaluator!.EvaluateAsync(route.Policy!, scope.Accessor.Current, ct).ConfigureAwait(false);
        return decision.Allowed ? null : Reported(Denied("policy-denied", $"Policy '{route.Policy}' denied the caller."), route.Id, scope);
    }

    /// <summary>The whole gate as a failure, for routes that do not need the verdict itself (events).</summary>
    /// <remarks>Completes synchronously unless a policy evaluator has to be awaited.</remarks>
    public static ValueTask<Failure?> CheckAsync(RouteDescriptor route, DispatchScope scope, CancellationToken ct)
    {
        var verdict = Evaluate(route, scope, ct);
        return verdict switch
        {
            Verdict.Allowed => default,
            Verdict.PolicyRequired => EvaluatePolicyAsync(route, scope, ct),
            _ => new(FailureFor(verdict, route, scope)),
        };
    }

    /// <summary>The check that holds even when no route exists, so a missing caller surfaces whether or not anything listens.</summary>
    public static Failure? RequireCaller(Type message, DispatchScope scope) =>
        scope.Accessor.HasCaller ? null : Reported(NoCallerFailure, message.FullName ?? message.Name, scope);

    /// <summary>Returns the failure, after reporting it when it refuses the caller.</summary>
    public static Failure Reported(Failure failure, string route, DispatchScope scope)
    {
        if (failure.Kind == FailureKind.Denied)
        {
            scope.ReportDenied(route, failure.Code);
        }

        return failure;
    }

    // Built once: the same denial every time, so a call without a caller allocates nothing.
    private static readonly Failure NoCallerFailure = Denied("no-caller-context", "No caller is set for this scope.");

    private static Failure Denied(string code, string detail) => new(FailureKind.Denied, code, detail);

    // An undefined kind (a custom ICallerContext returning an out-of-range value) is never included: the shift wraps from 32 on, and
    // masking with All drops bits that no kind has.
    private static bool Includes(this CallerKinds allowed, CallerKind kind) =>
        (uint)kind < 32 && ((allowed & CallerKinds.All) & (CallerKinds)(1 << (int)kind)) != 0;
}
