using System;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>Registers Sinew with dependency injection.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the dispatcher and its services. Call the generated <c>Add{Module}Module()</c> method of every
    /// project that contains handlers as well.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options. May be called more than once; the calls accumulate.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSinew(this IServiceCollection services, Action<SinewOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = GetOrAddOptions(services);
        configure?.Invoke(options);
        options.ApplyServiceRegistrations(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SinewTelemetry>();
        services.TryAddSingleton<RouteTable>();
        services.TryAddSingleton<IRouteManifest>(static sp => RouteManifest.Create(sp.GetRequiredService<RouteTable>().Descriptors));
        services.TryAddScoped<ICallerContextAccessor, CallerContextAccessor>();
        services.TryAddScoped<ICallerContext, CallerContextView>();
        services.TryAddScoped<NestingDepthSeed>();
        services.TryAddScoped<IDispatcher, Dispatcher>();
        services.TryAddScoped<ILocalEventDelivery>(static sp => sp.GetRequiredService<IDispatcher>() as ILocalEventDelivery
            ?? throw new InvalidOperationException("The registered IDispatcher cannot deliver received events to local handlers. The consumer host needs the dispatcher that AddSinew() registers."));
        services.TryAddScoped<IAccessCheck>(static sp => sp.GetRequiredService<IDispatcher>() as IAccessCheck
            ?? throw new InvalidOperationException("The registered IDispatcher cannot check access before an idempotent replay. Routes mapped with WithIdempotency() need the dispatcher that AddSinew() registers."));
        return services;
    }

    /// <summary>Registers a generated route. Called by generated module registration; calling it twice is harmless.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="route">The generated route.</param>
    /// <returns>The same collection.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IServiceCollection AddSinewRoute(this IServiceCollection services, Route route)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton(route));
        return services;
    }

    /// <summary>Registers a generated event route. Called by generated module registration; calling it twice is harmless.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="route">The generated event route.</param>
    /// <returns>The same collection.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IServiceCollection AddSinewEventRoute(this IServiceCollection services, EventRoute route)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton(route));
        return services;
    }

    private static SinewOptions GetOrAddOptions(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(SinewOptions) && descriptor.ImplementationInstance is SinewOptions existing)
            {
                return existing;
            }
        }

        var created = new SinewOptions();
        services.AddSingleton(created);
        return created;
    }
}
