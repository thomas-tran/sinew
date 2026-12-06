using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>
/// Takes over an integration event from <c>PublishAsync</c>. Internal: <c>Sinew.Messaging</c> implements it through
/// <c>InternalsVisibleTo</c>, so the seam adds no public API that would have to be kept after 1.0.
/// </summary>
internal interface IIntegrationEventPublisher
{
    ValueTask PublishAsync(IIntegrationEvent evt, CancellationToken ct);
}
