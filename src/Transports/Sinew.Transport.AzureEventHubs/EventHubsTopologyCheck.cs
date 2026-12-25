using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Fails host start-up unless every mapped event hub and consumer group exists, so a missing one shows at deployment, not on the first event.</summary>
internal sealed class EventHubsTopologyCheck(AzureEventHubsTransport transport) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken) =>
        await transport.CheckTopologyAsync(cancellationToken).ConfigureAwait(false);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
