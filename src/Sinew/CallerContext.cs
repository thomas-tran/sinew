using System;
using System.Collections.Generic;
using System.Security.Claims;

namespace Sinew;

/// <summary>The caller of a dispatch. Only entry adapters create non-system callers.</summary>
public sealed class CallerContext : ICallerContext
{
    private static readonly IReadOnlyList<Claim> NoClaims = [];

    private CallerContext(
        CallerKind kind,
        string? userId,
        string? serviceId,
        string? tenant,
        DateTimeOffset? deadline,
        string? actingFor,
        IReadOnlyList<Claim>? claims,
        string entry,
        string? reason)
    {
        Kind = kind;
        UserId = userId;
        ServiceId = serviceId;
        Tenant = tenant;
        Deadline = deadline;
        ActingFor = actingFor;
        Claims = claims ?? NoClaims;
        Entry = entry;
        Reason = reason;
    }

    /// <inheritdoc />
    public CallerKind Kind { get; }

    /// <inheritdoc />
    public string? UserId { get; }

    /// <inheritdoc />
    public string? ServiceId { get; }

    /// <inheritdoc />
    public string? Tenant { get; }

    /// <inheritdoc />
    public DateTimeOffset? Deadline { get; }

    /// <inheritdoc />
    public string? ActingFor { get; }

    /// <inheritdoc />
    public IReadOnlyList<Claim> Claims { get; }

    /// <summary>The entry adapter that created the context, for example <c>http</c>, <c>consumer</c>, <c>job</c> or <c>test</c>.</summary>
    internal string Entry { get; }

    /// <summary>The audited reason of a <see cref="CallerKind.System"/> caller.</summary>
    internal string? Reason { get; }

    /// <summary>
    /// Creates the caller for background work such as jobs and saga timeouts. The reason is required and appears in audit records.
    /// </summary>
    /// <param name="reason">Why the system acts, for example the job name.</param>
    /// <returns>A <see cref="CallerKind.System"/> caller.</returns>
    public static CallerContext System(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A system caller needs a reason, because every elevation is audited. Pass the job or schedule name.", nameof(reason));
        }

        return new CallerContext(CallerKind.System, null, "system:" + reason, null, null, null, null, "job", reason);
    }

    internal static CallerContext Create(
        CallerKind kind,
        string entry,
        string? userId = null,
        string? serviceId = null,
        string? tenant = null,
        DateTimeOffset? deadline = null,
        string? actingFor = null,
        IReadOnlyList<Claim>? claims = null) =>
        new(kind, userId, serviceId, tenant, deadline, actingFor, claims, entry, null);

    internal CallerContext WithDeadline(DateTimeOffset deadline) =>
        new(Kind, UserId, ServiceId, Tenant, deadline, ActingFor, Claims, Entry, Reason);

    /// <inheritdoc />
    public override string ToString() => $"{Kind}:{UserId ?? ServiceId ?? "anonymous"}";
}
