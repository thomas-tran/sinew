using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

namespace OutboxShop;

// #region publish-outside-a-handler
/// <summary>Runs outside a request and outside a handler, for example from a <c>BackgroundService</c>.</summary>
public sealed class OrderImport(IServiceScopeFactory scopes)
{
    public async Task AnnounceAsync(OrderPlaced order, CancellationToken ct)
    {
        // Nobody called this code, so it says why it acts. The reason goes to the Sinew.Audit log category.
        await using var scope = scopes.CreateSystemScope("order-import");
        await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(order, ct);
    }
}
// #endregion publish-outside-a-handler
