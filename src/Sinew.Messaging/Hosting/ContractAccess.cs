using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// Applies the <c>[Access]</c> of a contract to the handlers that have no generated route to take it from: batch handlers and sagas.
/// </summary>
internal static class ContractAccess
{
    /// <summary>The access the type declares, or null when it declares none.</summary>
    public static RouteDescriptor? Of(Type message) =>
        message.GetCustomAttribute<AccessAttribute>(inherit: false) is { } access
            ? new RouteDescriptor(message.FullName ?? message.Name, RouteKind.Event, AccessLevel.Protected, access.Policy, access.Callers)
            : null;

    /// <summary>Makes the consumer the caller of the scope: a delivered message carries no user, so its handler runs as the workload.</summary>
    public static void SetCaller(IServiceProvider services, string consumer, string? tenant) =>
        services.GetRequiredService<ICallerContextAccessor>().Set(
            CallerContext.Create(CallerKind.Workload, "consumer", serviceId: "consumer:" + consumer, tenant: tenant));

    /// <summary>Throws when the caller of the scope may not send the message to a handler.</summary>
    public static ValueTask RequireAsync(IServiceProvider services, RouteDescriptor access, CancellationToken ct) =>
        services.GetRequiredService<ILocalEventDelivery>().RequireAccessAsync(access, ct);
}
