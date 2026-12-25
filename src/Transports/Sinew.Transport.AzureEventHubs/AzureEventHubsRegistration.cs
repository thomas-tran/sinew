using System;
using System.Diagnostics.Metrics;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Registers the Azure Event Hubs transport with the messaging builder.</summary>
public static class AzureEventHubsRegistration
{
    /// <summary>
    /// Sends and receives through Azure Event Hubs and authenticates with Microsoft Entra ID. No secret is accepted. The identity needs
    /// <c>Azure Event Hubs Data Sender</c> on the event hubs it sends to; to receive, <c>Azure Event Hubs Data Receiver</c> on the event hub
    /// and <c>Storage Blob Data Contributor</c> on the checkpoint container. Event hubs, consumer groups and the container must exist.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="fullyQualifiedNamespace">The namespace host name, for example <c>contoso.servicebus.windows.net</c>. Not a connection string.</param>
    /// <param name="checkpointContainerUri">
    /// The blob container that keeps the position of each consumer group, <c>https://{account}.blob.core.windows.net/{container}</c>, without a
    /// shared access signature; or <see langword="null"/> for a service that only sends. Consumers can share one container.
    /// </param>
    /// <param name="credential">The credential. Defaults to <see cref="DefaultAzureCredential"/>, which uses managed identity in Azure.</param>
    /// <param name="configure">Maps destinations to event hubs and changes the options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>event-hubs</c>.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The namespace looks like a connection string or a URL, or the container URI is not a plain https container URI.</exception>
    public static SinewMessagingBuilder UseAzureEventHubs(
        this SinewMessagingBuilder builder,
        string fullyQualifiedNamespace,
        Uri? checkpointContainerUri,
        TokenCredential? credential = null,
        Action<AzureEventHubsOptions>? configure = null,
        string name = "event-hubs")
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddressCheck.RequireNamespace(fullyQualifiedNamespace);
        if (checkpointContainerUri is not null)
        {
            AddressCheck.RequireContainer(checkpointContainerUri);
        }

        return builder.Register(name, new AzureEventHubsOptions(), configure, options =>
        {
            var identity = credential ?? new DefaultAzureCredential();
            return new EventHubsConnector(
                new EventHubsAddress(fullyQualifiedNamespace, identity, null),
                checkpointContainerUri is null ? null : new BlobContainerClient(checkpointContainerUri, identity),
                options);
        });
    }

    /// <summary>
    /// For the Event Hubs emulator and local development only, with checkpoints in the Azurite storage emulator. A connection string for a
    /// real namespace or storage account is refused, so that no shared key ends up in configuration. The checkpoint container is created when
    /// it is missing; event hubs and consumer groups come from the configuration file of the emulator.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">The emulator connection string, with <c>UseDevelopmentEmulator=true</c>.</param>
    /// <param name="storageConnectionString">The Azurite connection string, for example <c>UseDevelopmentStorage=true</c>.</param>
    /// <param name="configure">Maps destinations to event hubs and changes the options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>event-hubs-emulator</c>.</param>
    /// <param name="checkpointContainer">The name of the checkpoint container.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">A connection string is not one of an emulator.</exception>
    public static SinewMessagingBuilder UseAzureEventHubsEmulator(
        this SinewMessagingBuilder builder,
        string connectionString,
        string storageConnectionString,
        Action<AzureEventHubsOptions>? configure = null,
        string name = "event-hubs-emulator",
        string checkpointContainer = "sinew-checkpoints")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointContainer);
        AddressCheck.RequireEmulator(connectionString);
        AddressCheck.RequireStorageEmulator(storageConnectionString);
        return builder.Register(name, new AzureEventHubsOptions { CreateCheckpointContainer = true }, configure, options => new EventHubsConnector(
            new EventHubsAddress(null, null, connectionString), new BlobContainerClient(storageConnectionString, checkpointContainer), options));
    }

    private static SinewMessagingBuilder Register(
        this SinewMessagingBuilder builder, string name, AzureEventHubsOptions options, Action<AzureEventHubsOptions>? configure, Func<AzureEventHubsOptions, IEventHubsConnector> connect)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        configure?.Invoke(options);
        builder.Services.AddSingleton(sp => new AzureEventHubsTransport(
            name, connect(options), options, sp.GetService<TimeProvider>(), sp.GetService<IMeterFactory>(), sp.GetService<ILogger<AzureEventHubsTransport>>()));
        builder.Services.AddSingleton<ITransport>(static sp => sp.GetRequiredService<AzureEventHubsTransport>());
        builder.Services.AddSingleton<IHostedService>(static sp => new EventHubsTopologyCheck(sp.GetRequiredService<AzureEventHubsTransport>()));
        return builder;
    }
}
