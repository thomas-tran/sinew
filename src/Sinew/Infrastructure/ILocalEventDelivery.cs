using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>
/// Runs the local <c>IEventHandler</c>s of an event that arrived from outside the process, through the same generated event routes
/// <c>PublishAsync</c> uses for in-process events (access gate, telemetry, publish strategy). The consumer host calls it for an
/// integration event after the message was received, so no handler is found by reflection. Internal: <c>Sinew.Messaging</c> reaches it
/// through <c>InternalsVisibleTo</c>, so no public API has to be kept after 1.0.
/// </summary>
internal interface ILocalEventDelivery
{
    ValueTask DeliverAsync(IEvent evt, CancellationToken ct);

    /// <summary>
    /// Runs the access gate for work the consumer host hands to application code without an event route, such as a batch handler.
    /// </summary>
    /// <exception cref="DispatchFailedException">The scope's caller may not use <paramref name="route"/>.</exception>
    ValueTask RequireAccessAsync(RouteDescriptor route, CancellationToken ct);
}
