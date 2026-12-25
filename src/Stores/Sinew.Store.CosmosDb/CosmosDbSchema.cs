using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;

namespace Sinew.Store.CosmosDb;

/// <summary>The container the store needs. Create it with your infrastructure code, or with this class from a deployment step.</summary>
public static class CosmosDbSchema
{
    // Bytes and free text that no query filters on. Leaving them out of the index makes every write cheaper.
    private static readonly string[] UnindexedPaths =
    [
        "/envelope/?", "/payload/?", "/payloadHash/?", "/requestHash/?", "/result/?", "/state/?", "/recentMessageIds/*",
        "/lastError/?", "/description/?", "/resolutionNote/?",
    ];

    /// <summary>
    /// The container's settings: the partition key path, an index without the payloads, and a time to live that is on without a default,
    /// so only the store's lock and commit documents expire on their own.
    /// </summary>
    /// <param name="containerId">The container's name.</param>
    /// <param name="options">The options the store is registered with.</param>
    /// <returns>The settings. Change them before you create the container, for example to index less of your own documents.</returns>
    public static ContainerProperties DefineContainer(string containerId, CosmosDbStoreOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(containerId);
        var properties = new ContainerProperties(containerId, (options ?? new CosmosDbStoreOptions()).Validated().PartitionKeyPath) { DefaultTimeToLive = -1 };
        properties.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = "/*" });
        foreach (var path in UnindexedPaths)
        {
            properties.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = path });
        }

        return properties;
    }

    /// <summary>
    /// Creates the container with <see cref="DefineContainer"/> unless it exists. An existing container is not changed. The store never
    /// calls this. Creating a container needs a control plane role, which the service itself should not have.
    /// </summary>
    /// <param name="database">The database, which must exist.</param>
    /// <param name="containerId">The container's name.</param>
    /// <param name="options">The options the store is registered with.</param>
    /// <param name="throughput">The container's own throughput, or <see langword="null"/> for serverless accounts and shared throughput.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>A task.</returns>
    public static async Task CreateIfNotExistsAsync(
        Database database, string containerId, CosmosDbStoreOptions? options = null, ThroughputProperties? throughput = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        await database.CreateContainerIfNotExistsAsync(DefineContainer(containerId, options), throughput, cancellationToken: ct).ConfigureAwait(false);
    }
}
