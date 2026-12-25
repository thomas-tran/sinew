using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Hosting;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// Refuses to start on an account or container where the store would lose its guarantees. It reads settings only and changes nothing.
/// </summary>
internal sealed class CosmosDbStartupCheck(CosmosDbMessageStore store) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var container = store.Partition.Container;
        var client = container.Database.Client;
        RequireEncryption(client.Endpoint);
        RequireSettings(await ReadContainerAsync(container, cancellationToken).ConfigureAwait(false), store.Options);

        var account = await client.ReadAccountAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        RequireAccount(client.ClientOptions.ConsistencyLevel ?? account.Consistency.DefaultConsistencyLevel, account.WritableRegions.Count());
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static void RequireEncryption(Uri endpoint)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("The Cosmos DB client uses an endpoint without TLS. Use the account's https endpoint.");
        }
    }

    internal static void RequireSettings(ContainerProperties container, CosmosDbStoreOptions options)
    {
        if (container.PartitionKeyPaths is not [var path] || path != options.PartitionKeyPath)
        {
            throw new InvalidOperationException(
                $"The Cosmos DB container has the partition key path {string.Join(", ", container.PartitionKeyPaths ?? [])} and the store expects {options.PartitionKeyPath}. Set {nameof(CosmosDbStoreOptions)}.{nameof(CosmosDbStoreOptions.PartitionKeyPath)}, or use a container created with {nameof(CosmosDbSchema)}.");
        }

        if (container.DefaultTimeToLive != -1)
        {
            throw new InvalidOperationException(
                "The Cosmos DB container needs a default time to live of -1 (on, no default). A default in seconds would delete messages that were not sent and saga state; without the setting, documents the store no longer needs would stay.");
        }

        if (container.IndexingPolicy.IndexingMode != IndexingMode.Consistent)
        {
            throw new InvalidOperationException("The Cosmos DB container is not indexed consistently, so the store would miss messages. Set the indexing mode to consistent.");
        }
    }

    internal static void RequireAccount(ConsistencyLevel consistency, int writeRegions)
    {
        if (consistency is ConsistencyLevel.Eventual or ConsistencyLevel.ConsistentPrefix)
        {
            throw new InvalidOperationException(
                $"The Cosmos DB consistency level is {consistency}. The store needs {ConsistencyLevel.Session} or stronger, or a transaction may not see what the same process committed before. Change it on the account, or on the client if it is set there.");
        }

        if (writeRegions > 1)
        {
            throw new InvalidOperationException(
                "The Cosmos DB account accepts writes in more than one region. Two regions could then handle the same message, because the later write silently wins. Use an account with a single write region.");
        }
    }

    private static async Task<ContainerProperties> ReadContainerAsync(Container container, CancellationToken ct)
    {
        try
        {
            return (await container.ReadContainerAsync(cancellationToken: ct).ConfigureAwait(false)).Resource;
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"The Cosmos DB container '{container.Id}' does not exist in database '{container.Database.Id}'. Create it with your infrastructure code or with {nameof(CosmosDbSchema)}.{nameof(CosmosDbSchema.CreateIfNotExistsAsync)}. The store does not create it.",
                exception);
        }
        catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                "The identity may not read the Cosmos DB container. Give it the role Cosmos DB Built-in Data Contributor, scoped to the container.", exception);
        }
    }
}
