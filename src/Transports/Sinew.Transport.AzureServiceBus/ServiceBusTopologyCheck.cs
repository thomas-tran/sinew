using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// Fails host start-up unless every configured queue, topic and declared subscription exists as configured, so a missing entity shows at
/// deployment, not on the first message. In create mode it creates what is missing first.
/// </summary>
internal sealed class ServiceBusTopologyCheck(AzureServiceBusTransport transport) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken) =>
        await transport.PrepareTopologyAsync(cancellationToken).ConfigureAwait(false);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
