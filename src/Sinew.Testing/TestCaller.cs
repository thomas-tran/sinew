using System;

namespace Sinew.Testing;

/// <summary>Builds callers of every kind for tests. Production callers come only from entry adapters.</summary>
public static class TestCaller
{
    /// <summary>A signed-in user.</summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="tenant">The tenant the user belongs to, if any.</param>
    /// <returns>A <see cref="CallerKind.User"/> caller.</returns>
    public static ICallerContext User(string userId, string? tenant = null) =>
        CallerContext.Create(CallerKind.User, "test", userId: userId, tenant: tenant);

    /// <summary>A user of the given tenant.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="userId">The user ID.</param>
    /// <returns>A <see cref="CallerKind.User"/> caller.</returns>
    public static ICallerContext Tenant(string tenant, string userId = "tenant-user") => User(userId, tenant);

    /// <summary>Another service.</summary>
    /// <param name="serviceId">The service ID.</param>
    /// <returns>A <see cref="CallerKind.Service"/> caller.</returns>
    public static ICallerContext Service(string serviceId) =>
        CallerContext.Create(CallerKind.Service, "test", serviceId: serviceId);

    /// <summary>A workload identity.</summary>
    /// <param name="workloadId">The workload ID.</param>
    /// <returns>A <see cref="CallerKind.Workload"/> caller.</returns>
    public static ICallerContext Workload(string workloadId) =>
        CallerContext.Create(CallerKind.Workload, "test", serviceId: workloadId);

    /// <summary>A device.</summary>
    /// <param name="deviceId">The device ID.</param>
    /// <returns>A <see cref="CallerKind.Device"/> caller.</returns>
    public static ICallerContext Device(string deviceId) =>
        CallerContext.Create(CallerKind.Device, "test", serviceId: deviceId);

    /// <summary>An agent acting on behalf of a user.</summary>
    /// <param name="agentId">The agent ID.</param>
    /// <param name="actingFor">The user the agent acts for.</param>
    /// <returns>A <see cref="CallerKind.Agent"/> caller.</returns>
    public static ICallerContext Agent(string agentId, string actingFor) =>
        CallerContext.Create(CallerKind.Agent, "test", serviceId: agentId, actingFor: actingFor);

    /// <summary>The system itself, for background work.</summary>
    /// <param name="reason">Why the system acts. Required, as in production.</param>
    /// <returns>A <see cref="CallerKind.System"/> caller.</returns>
    public static ICallerContext System(string reason) => CallerContext.System(reason);

    /// <summary>Copies a caller and gives it a deadline, for admission tests.</summary>
    /// <param name="caller">The caller to copy.</param>
    /// <param name="deadline">The deadline.</param>
    /// <returns>A caller with the same identity and the given deadline.</returns>
    public static ICallerContext WithDeadline(ICallerContext caller, DateTimeOffset deadline)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller is CallerContext context
            ? context.WithDeadline(deadline)
            : CallerContext.Create(caller.Kind, "test", caller.UserId, caller.ServiceId, caller.Tenant, deadline, caller.ActingFor, caller.Claims);
    }
}
