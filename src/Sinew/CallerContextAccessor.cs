using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Sinew;

/// <summary>Holds the caller of the current DI scope. Entry adapters set it once, before dispatching.</summary>
public interface ICallerContextAccessor
{
    /// <summary>The caller. Throws <see cref="InvalidOperationException"/> if no entry adapter set one.</summary>
    ICallerContext Current { get; }

    /// <summary><see langword="true"/> once a caller has been set.</summary>
    bool HasCaller { get; }

    /// <summary>Sets the caller. A second call with a different identity throws.</summary>
    /// <param name="caller">The verified caller.</param>
    void Set(ICallerContext caller);
}

internal sealed class CallerContextAccessor : ICallerContextAccessor
{
    private ICallerContext? _current;

    public bool HasCaller => _current is not null;

    public ICallerContext Current => _current
        ?? throw new InvalidOperationException(
            "No caller context is set for this scope. An entry adapter (HTTP binding, consumer host, job runner or test host) must call ICallerContextAccessor.Set before dispatching. "
            + "A hosted service should create a scope and set CallerContext.System(\"job-name\").");

    public void Set(ICallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (_current is { } existing && !ReferenceEquals(existing, caller) && !SameIdentity(existing, caller))
        {
            throw new InvalidOperationException(
                $"The caller of this scope is already {existing}. A scope has one caller; create a new scope to dispatch as {caller}.");
        }

        _current = caller;
    }

    // Claims and deadline are part of the identity: swapping them on a live scope would change what the caller may do.
    private static bool SameIdentity(ICallerContext a, ICallerContext b) =>
        a.Kind == b.Kind
        && a.UserId == b.UserId
        && a.ServiceId == b.ServiceId
        && a.Tenant == b.Tenant
        && a.ActingFor == b.ActingFor
        && a.Deadline == b.Deadline
        && a.Claims.Select(c => (c.Type, c.Value)).SequenceEqual(b.Claims.Select(c => (c.Type, c.Value)));
}

/// <summary>A scoped view of the accessor, so an injected <see cref="ICallerContext"/> always reflects the current caller.</summary>
internal sealed class CallerContextView(ICallerContextAccessor accessor) : ICallerContext
{
    public CallerKind Kind => accessor.Current.Kind;

    public string? UserId => accessor.Current.UserId;

    public string? ServiceId => accessor.Current.ServiceId;

    public string? Tenant => accessor.Current.Tenant;

    public DateTimeOffset? Deadline => accessor.Current.Deadline;

    public string? ActingFor => accessor.Current.ActingFor;

    public IReadOnlyList<Claim> Claims => accessor.Current.Claims;
}
