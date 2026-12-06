using System;
using System.Diagnostics.Metrics;
using Azure.Storage.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>Registers the Azure Storage Queues transport with the messaging builder.</summary>
public static class AzureStorageQueuesRegistration
{
    /// <summary>
    /// Sends outbox rows through Azure Storage Queues using a connection string: a storage account string with a key or shared access
    /// signature, or <c>UseDevelopmentStorage=true</c> for the Azurite emulator. For Microsoft Entra ID, use the overload that takes a client factory.
    /// Resolve <see cref="AzureStorageQueuesTransport"/> to subscribe.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">The storage account connection string.</param>
    /// <param name="configure">Changes the adapter options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>storage-queues</c>.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseAzureStorageQueues(
        this SinewMessagingBuilder builder, string connectionString, Action<AzureStorageQueuesOptions>? configure = null, string name = "storage-queues")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseAzureStorageQueues((_, clientOptions) => new QueueServiceClient(connectionString, clientOptions), configure, name);
    }

    /// <summary>
    /// Sends outbox rows through Azure Storage Queues with a client you create, for example with a <c>TokenCredential</c> for
    /// managed identity. The factory receives the client options the adapter needs (Base64 message encoding) and must pass them to the client.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="clientFactory">Creates the <see cref="QueueServiceClient"/> from the service provider and the client options.</param>
    /// <param name="configure">Changes the adapter options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>storage-queues</c>.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseAzureStorageQueues(
        this SinewMessagingBuilder builder,
        Func<IServiceProvider, QueueClientOptions, QueueServiceClient> clientFactory,
        Action<AzureStorageQueuesOptions>? configure = null,
        string name = "storage-queues")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(clientFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        builder.Services.AddSingleton(sp =>
        {
            var options = new AzureStorageQueuesOptions();
            configure?.Invoke(options);
            return new AzureStorageQueuesTransport(
                name,
                clientOptions => clientFactory(sp, clientOptions),
                options,
                sp.GetService<TimeProvider>(),
                sp.GetService<IMeterFactory>(),
                sp.GetService<ILogger<AzureStorageQueuesTransport>>());
        });
        builder.Services.AddSingleton<ITransport>(static sp => sp.GetRequiredService<AzureStorageQueuesTransport>());
        return builder;
    }
}
