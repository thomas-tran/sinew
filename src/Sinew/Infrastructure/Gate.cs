using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>The checks every dispatch passes before any user code runs: admission, then access.</summary>
internal static class Gate
{
    /// <summary>Rejects dispatches that recurse too deep or whose caller no longer wants the answer.</summary>
    /// <exception cref="OperationCanceledException">The token is already cancelled; no work is started for a caller that has left.</exception>
    public static Failure? Admit(DispatchScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (scope.Depth >= scope.Options.MaxNestingDepth)
        {
            return new Failure(
                FailureKind.Error,
                "max-nesting-depth",
                $"Handlers dispatched {scope.Options.MaxNestingDepth} levels deep. Look for a handler that dispatches itself, or raise SinewOptions.MaxNestingDepth.");
        }

        if (scope.Accessor.HasCaller
            && scope.Accessor.Current.Deadline is { } deadline
            && deadline <= scope.Time.GetUtcNow())
        {
            return new Failure(FailureKind.Shed, "deadline-expired", "The caller deadline has passed.");
        }

        return null;
    }

    /// <summary>Fails closed: no caller, wrong caller kind, a missing evaluator or a refused policy all deny.</summary>
    /// <remarks>Completes synchronously unless a policy evaluator has to be awaited.</remarks>
    public static ValueTask<Failure?> AuthorizeAsync(RouteDescriptor route, DispatchScope scope, CancellationToken ct)
    {
        if (RequireCaller(scope) is { } noCaller)
        {
            return new(noCaller);
        }

        if (route.Access == AccessLevel.Internal)
        {
            return default;
        }

        var caller = scope.Accessor.Current;
        if (!route.Callers.Includes(caller.Kind))
        {
            return new(Denied("caller-kind-not-allowed", $"{caller.Kind} callers may not call {route.Id}."));
        }

        if (route.Policy is null)
        {
            return default;
        }

        return scope.PolicyEvaluator is { } evaluator
            ? EvaluatePolicyAsync(route, caller, evaluator, ct)
            : new(Denied("no-policy-evaluator", $"{route.Id} requires policy '{route.Policy}' but no IAccessPolicyEvaluator is registered."));
    }

    /// <summary>The check that holds even when no route exists, so a missing caller surfaces whether or not anything listens.</summary>
    public static Failure? RequireCaller(DispatchScope scope) =>
        scope.Accessor.HasCaller ? null : Denied("no-caller-context", "No caller is set for this scope.");

    private static async ValueTask<Failure?> EvaluatePolicyAsync(RouteDescriptor route, ICallerContext caller, IAccessPolicyEvaluator evaluator, CancellationToken ct)
    {
        var decision = await evaluator.EvaluateAsync(route.Policy!, caller, ct).ConfigureAwait(false);
        return decision.Allowed ? null : Denied("policy-denied", $"Policy '{route.Policy}' denied the caller.");
    }

    private static Failure Denied(string code, string detail) => new(FailureKind.Denied, code, detail);

    // An undefined kind (a custom ICallerContext returning an out-of-range value) is never included.
    private static bool Includes(this CallerKinds allowed, CallerKind kind) =>
        Enum.IsDefined(kind) && (allowed & (CallerKinds)(1 << (int)kind)) != 0;
}
