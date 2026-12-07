using System;
using System.Security.Cryptography;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AspireShop.AppHost;

/// <summary>The Azurite container with the one storage account the sample uses, and the connection string that reaches it.</summary>
public sealed class AzuriteResource(IResourceBuilder<ContainerResource> container, string account, string key)
{
    /// <summary>The image Testcontainers and the CI smoke test also use. The tag is pinned so an upstream release cannot change a run.</summary>
    public const string Image = "mcr.microsoft.com/azure-storage/azurite";

    public const string Tag = "3.38.0";

    public IResourceBuilder<ContainerResource> Container { get; } = container;

    /// <summary>The storage connection string. It is resolved when the container's port is known, so it is an expression, not text.</summary>
    public ReferenceExpression ConnectionString
    {
        get
        {
            var queue = Container.GetEndpoint("queue");
            return ReferenceExpression.Create($"DefaultEndpointsProtocol=http;AccountName={account};AccountKey={key};QueueEndpoint=http://{queue.Property(EndpointProperty.HostAndPort)}/{account}");
        }
    }

    // #region add-azurite
    public static AzuriteResource Add(IDistributedApplicationBuilder builder, string name)
    {
        // A random account key for every run, so no storage credential is written in the repository. Azurite creates the account
        // from AZURITE_ACCOUNTS (name:base64key) instead of its well-known development account.
        const string account = "shopstorage";
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        var container = builder.AddContainer(name, Image, Tag)
            // The image starts all three Azurite services by default. The shop uses queues only.
            .WithEntrypoint("azurite-queue")
            // The Azure SDK sends a newer service API version than the emulator lists. --inMemoryPersistence keeps nothing on disk,
            // which fits a key that changes on every run: old messages could not be decrypted anyway.
            .WithArgs("--queueHost", "0.0.0.0", "--skipApiVersionCheck", "--inMemoryPersistence")
            .WithEnvironment("AZURITE_ACCOUNTS", $"{account}:{key}")
            .WithHttpEndpoint(targetPort: 10001, name: "queue");
        return new AzuriteResource(container, account, key);
    }
    // #endregion add-azurite
}
