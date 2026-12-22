using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging;

/// <summary>
/// Resolves the batch handler of a contract. The generated modules register the ones they find under a key, so a registration of
/// <see cref="IBatchHandler{T}"/> without a key, which is how an application registers its own, is used first whatever the order.
/// </summary>
internal static class DiscoveredBatchHandlers
{
    // The generator writes the same text (BatchHandlerPlanner.ServiceKey).
    private const string Key = "Sinew.BatchHandler";

    public static IBatchHandler<T>? Find<T>(IServiceProvider services)
        where T : notnull =>
        services.GetService<IBatchHandler<T>>() ?? (services as IKeyedServiceProvider)?.GetKeyedService<IBatchHandler<T>>(Key);

    /// <summary>Fails when the subscription has no handler, or modules of two projects each bring one and nothing says which to use.</summary>
    public static void Check<T>(IServiceProvider services, string consumer)
        where T : notnull
    {
        var contract = typeof(T).Name;
        if (Find<T>(services) is null)
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' collects batches of {contract}, but no IBatchHandler<{contract}> is registered. The Add{{Module}}Module() generated in the project of the handler registers a public or internal class that is not generic; call it. Otherwise register one, for example services.AddScoped<IBatchHandler<{contract}>, YourBatchHandler>().");
        }

        if (services.GetService<IBatchHandler<T>>() is not null)
        {
            return;
        }

        var discovered = services.GetKeyedServices<IBatchHandler<T>>(Key).Select(h => h.GetType().FullName).ToArray();
        if (discovered.Length > 1)
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' collects batches of {contract}, but {discovered.Length} modules register a batch handler for it: {string.Join(", ", discovered)}. A batch goes to one handler. Remove all but one, or register the one to use, for example services.AddScoped<IBatchHandler<{contract}>, YourBatchHandler>().");
        }
    }
}
