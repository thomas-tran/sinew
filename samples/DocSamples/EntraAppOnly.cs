using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.AspNetCore;

namespace DocSamples.Entra;

// #region service-route
/// <summary>Called by other services with an Entra app-only token, and by signed-in users.</summary>
[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record GetStockLevel(string Sku) : IQuery<int>;

public sealed class GetStockLevelHandler(ICallerContext caller) : IQueryHandler<GetStockLevel, int>
{
    public ValueTask<int> HandleAsync(GetStockLevel query, CancellationToken ct) =>
        // For an app-only caller, caller.Kind is Service and caller.ServiceId is the calling application's ID.
        new(caller.Kind == CallerKind.Service ? 0 : 12);
}
// #endregion service-route

public static class EntraSetup
{
    // #region entra-allowlist
    public static IServiceCollection AllowTheBillingAndWarehouseApps(IServiceCollection services) =>
        services.AddSinewEntraAppOnly(options =>
        {
            // Application (client) IDs, compared with the azp claim and, for v1 tokens, appid.
            options.AllowedApplications.Add("11111111-1111-1111-1111-111111111111");
            options.AllowedApplications.Add("22222222-2222-2222-2222-222222222222");
        });
    // #endregion entra-allowlist

    // #region entra-report-only
    public static IServiceCollection WatchWhoWouldBeDenied(IServiceCollection services) =>
        services.AddSinewEntraAppOnly(options =>
        {
            // Logs and counts each app-only caller that is not on the list, and lets the call through.
            options.ReportOnly = true;
            options.AllowedApplications.Add("11111111-1111-1111-1111-111111111111");
        });
    // #endregion entra-report-only
}
