using System;
using System.Diagnostics.Metrics;
using System.Linq;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

/// <summary>Registers the ASP.NET Core services of Sinew.</summary>
public static class AspNetCoreServiceCollectionExtensions
{
    /// <summary>
    /// Evaluates the policy named by <see cref="AccessAttribute.Policy"/> with ASP.NET Core's
    /// <c>IAuthorizationService</c>, and gives each mapped message its route ID as the default OpenAPI operation ID. Call it next to
    /// <c>AddSinew()</c> and <c>AddAuthorization()</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSinewAspNetCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<PolicySchemeWarning>();
        services.TryAddScoped<IAccessPolicyEvaluator, AuthorizationPolicyEvaluator>();
        services.TryAddEnumerable(ServiceDescriptor.Transient<IApiDescriptionProvider, OperationIds>());
        return services;
    }

    /// <summary>
    /// Maps Microsoft Entra app-only tokens (no <c>scp</c> claim) from the applications in
    /// <see cref="EntraAppOnlyOptions.AllowedApplications"/> to service callers, and denies the others. Without it, an app-only token
    /// that has a subject and no <c>idtyp</c> claim is mapped to a user. See <see cref="EntraAppOnlyOptions"/> for what it does not check.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the allowlist and the mode.</param>
    /// <returns>The same collection.</returns>
    /// <exception cref="InvalidOperationException">It was already added, or the allowlist is empty and <see cref="EntraAppOnlyOptions.ReportOnly"/> is off, which would deny every app-only caller.</exception>
    /// <exception cref="ArgumentException">An allowlist entry is blank.</exception>
    public static IServiceCollection AddSinewEntraAppOnly(this IServiceCollection services, Action<EntraAppOnlyOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => d.ServiceType == typeof(EntraAppOnlyPolicy)))
        {
            throw new InvalidOperationException("AddSinewEntraAppOnly was already called. A service has one allowlist.");
        }

        var options = new EntraAppOnlyOptions();
        configure(options);
        foreach (var application in options.AllowedApplications)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(application, nameof(options.AllowedApplications));
        }

        if (options.AllowedApplications.Count == 0 && !options.ReportOnly)
        {
            throw new InvalidOperationException(
                "The Entra app-only allowlist is empty and ReportOnly is off, so every app-only caller would be denied. Add the application IDs to AllowedApplications, or set ReportOnly to log who calls first.");
        }

        services.AddSingleton(sp => new EntraAppOnlyPolicy(
            options,
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<EntraAppOnlyPolicy>()));
        return services;
    }
}
