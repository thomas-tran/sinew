using System;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureFunctions;

/// <summary>Registers the Service Bus trigger adapter.</summary>
public static class AzureFunctionsRegistration
{
    /// <summary>
    /// Registers <see cref="ServiceBusTriggerAdapter"/> as a singleton. Call it after <c>AddSinewMessaging(...)</c>, which declares the
    /// subscriptions the adapter runs. In the same configuration call <c>UseHost(h =&gt; h.RunReceivers = false)</c>: the trigger delivers
    /// the messages, so no receiver may also read the entity.
    /// </summary>
    /// <param name="services">The service collection of the worker.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSinewServiceBusTrigger(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => new ServiceBusTriggerAdapter(
            sp.GetService<SubscriptionSinks>(),
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILogger<ServiceBusTriggerAdapter>>()));
        return services;
    }
}
