using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sinew.AspNetCore;

/// <summary>Registers the ASP.NET Core services of Sinew.</summary>
public static class AspNetCoreServiceCollectionExtensions
{
    /// <summary>
    /// Evaluates the policy named by <see cref="AccessAttribute.Policy"/> with ASP.NET Core's
    /// <c>IAuthorizationService</c>. Call it next to <c>AddSinew()</c> and <c>AddAuthorization()</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSinewAspNetCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IAccessPolicyEvaluator, AuthorizationPolicyEvaluator>();
        return services;
    }
}
