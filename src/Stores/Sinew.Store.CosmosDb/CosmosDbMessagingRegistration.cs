using System;
using System.Diagnostics.Metrics;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb;

/// <summary>Registers the Azure Cosmos DB store with the messaging builder.</summary>
public static class CosmosDbMessagingRegistration
{
    /// <summary>
    /// Keeps the outbox, inbox, saga state, quarantine, receipts, schedules and relay leases in an Azure Cosmos DB for NoSQL container,
    /// with Microsoft Entra ID. The container must exist: the host checks it at startup and never creates it. The identity needs the data
    /// plane role <c>Cosmos DB Built-in Data Contributor</c> on the container.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="accountEndpoint">The account, <c>https://{account}.documents.azure.com</c>, without a key.</param>
    /// <param name="databaseId">The database.</param>
    /// <param name="containerId">The container, for example one created with <see cref="CosmosDbSchema"/>.</param>
    /// <param name="credential">The credential. Defaults to <see cref="DefaultAzureCredential"/>, which uses managed identity in Azure.</param>
    /// <param name="configure">Changes the store options.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="accountEndpoint"/> is not a plain https endpoint, or an option is invalid.</exception>
    public static SinewMessagingBuilder UseCosmosDb(
        this SinewMessagingBuilder builder, Uri accountEndpoint, string databaseId, string containerId, TokenCredential? credential = null, Action<CosmosDbStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(accountEndpoint);
        RequireAccount(accountEndpoint);
        builder.UseCosmosDb(static sp => sp.GetRequiredService<OwnedClient>().Client, databaseId, containerId, configure);
        builder.Services.AddSingleton(_ => new OwnedClient(new CosmosClient(
            accountEndpoint.AbsoluteUri, credential ?? new DefaultAzureCredential(), new CosmosClientOptions { ApplicationName = "Sinew" })));
        return builder;
    }

    /// <summary>
    /// Keeps the outbox, inbox, saga state, quarantine, receipts, schedules and relay leases in an Azure Cosmos DB for NoSQL container,
    /// with a client you create: the one your own repositories use, or one for the emulator. The container of services disposes it only
    /// if it created it.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="client">Returns the client. It is called once.</param>
    /// <param name="databaseId">The database.</param>
    /// <param name="containerId">The container, for example one created with <see cref="CosmosDbSchema"/>.</param>
    /// <param name="configure">Changes the store options.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    public static SinewMessagingBuilder UseCosmosDb(
        this SinewMessagingBuilder builder, Func<IServiceProvider, CosmosClient> client, string databaseId, string containerId, Action<CosmosDbStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(databaseId);
        ArgumentException.ThrowIfNullOrEmpty(containerId);

        var options = new CosmosDbStoreOptions();
        configure?.Invoke(options);
        options = options.Validated();
        builder.Services.AddSingleton(sp => new CosmosDbMessageStore(
            client(sp).GetContainer(databaseId, containerId),
            sp.GetRequiredService<TimeProvider>(),
            options,
            new CosmosDbTelemetry(sp.GetService<IMeterFactory>(), sp.GetService<ILogger<CosmosDbMessageStore>>())));
        builder.Services.AddSingleton<IMessageStore>(static sp => sp.GetRequiredService<CosmosDbMessageStore>());
        builder.Services.AddSingleton<IHostedService>(static sp => new CosmosDbStartupCheck(sp.GetRequiredService<CosmosDbMessageStore>()));
        return builder;
    }

    // The messages never repeat the URI: whatever follows the host could be a key.
    private static void RequireAccount(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The Cosmos DB account needs an absolute https endpoint, https://{account}.documents.azure.com.", nameof(endpoint));
        }

        if (endpoint.UserInfo.Length > 0 || endpoint.PathAndQuery != "/" || endpoint.Fragment.Length > 0)
        {
            throw new ArgumentException("The Cosmos DB account endpoint has more than a host and a port. Leave out paths, keys and connection string parts: this overload signs in with Microsoft Entra ID.", nameof(endpoint));
        }
    }

    // A type of its own, so the container disposes this client and does not hand it to code that asks for a CosmosClient.
    private sealed class OwnedClient(CosmosClient client) : IDisposable
    {
        public CosmosClient Client => client;

        public void Dispose() => client.Dispose();
    }
}
