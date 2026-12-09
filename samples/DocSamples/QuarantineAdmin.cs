using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sinew.AspNetCore;

namespace DocSamples.QuarantineAdmin;

public static class QuarantineAdminSetup
{
    // #region map-quarantine
    public static void MapOperatorEndpoints(WebApplicationBuilder builder, WebApplication app)
    {
        // Only a caller who passes this policy reaches the endpoints. The policy is yours: role, scope or network rule.
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("Quarantine.Admin", policy => policy.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));

        // GET, POST replay and POST discard under /sinew/quarantine. The caller's sub claim is recorded as the actor.
        app.MapSinewQuarantine("Quarantine.Admin");
    }
    // #endregion map-quarantine
}
