using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Sinew.ClaimCheck.AzureBlob;

/// <summary>Large payloads are rare, so a wrong container or a missing role would otherwise show long after the deployment that caused it.</summary>
internal sealed class AzureBlobClaimCheckStartupCheck(AzureBlobClaimCheckStore store) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => store.CheckAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
