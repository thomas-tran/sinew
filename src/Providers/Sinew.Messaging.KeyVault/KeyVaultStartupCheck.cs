using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Sinew.Messaging.KeyVault;

/// <summary>Fails host start-up unless the current message key unwraps, so a missing permission or key shows at deployment, not on the first message.</summary>
internal sealed class KeyVaultStartupCheck(KeyVaultMessageKeyProvider provider) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken) =>
        await provider.CheckAsync(cancellationToken).ConfigureAwait(false);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
