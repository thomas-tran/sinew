using System;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Testcontainers.Azurite;
using Testcontainers.EventHubs;

[assembly: AssemblyFixture(typeof(Sinew.Transport.AzureEventHubs.Tests.Emulator.EventHubsEmulatorFixture))]

namespace Sinew.Transport.AzureEventHubs.Tests.Emulator;

/// <summary>
/// One Azure Event Hubs emulator, and the Azurite container it and the checkpoints are stored in, for the whole test assembly. Started only
/// when <c>SINEW_ACCEPT_EVENTHUBS_EMULATOR_EULA=Y</c> is set: the image runs only with <c>ACCEPT_EULA=Y</c>, which is acceptance of its
/// licence terms, and the repository does not accept them for you. Without it nothing is pulled or started, and every emulator test is
/// skipped with the reason. Docker being down is a skip too. The emulator is not the service: limits, throttling and Entra ID are not shown.
/// </summary>
public sealed class EventHubsEmulatorFixture : IAsyncLifetime
{
    /// <summary>The environment variable that records the person's acceptance of the licence terms.</summary>
    public const string AcceptVariable = "SINEW_ACCEPT_EVENTHUBS_EMULATOR_EULA";

    /// <summary>The pinned emulator image.</summary>
    public const string EmulatorImage = "mcr.microsoft.com/azure-messaging/eventhubs-emulator:2.2.1";

    /// <summary>The pinned storage emulator image. Same tag as the Storage Queues tests use.</summary>
    public const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.38.0";

    /// <summary>The event hub of the conformance kit, with <see cref="ConformanceGroup"/>.</summary>
    public const string ConformanceHub = "conformance";

    /// <summary>The consumer group of the conformance kit.</summary>
    public const string ConformanceGroup = "ck";

    /// <summary>The event hub of the behaviour tests, with <see cref="BehaviourGroup"/> and four partitions.</summary>
    public const string BehaviourHub = "orders";

    /// <summary>The consumer group of the behaviour tests.</summary>
    public const string BehaviourGroup = "billing";

    private EventHubsContainer? _emulator;
    private AzuriteContainer? _azurite;
    private INetwork? _network;

    /// <summary>Why the emulator cannot be used, or <see langword="null"/> when it runs.</summary>
    public string? Unavailable { get; private set; }

    /// <summary>The connection string of the emulator.</summary>
    public string ConnectionString => _emulator!.GetConnectionString();

    /// <summary>The connection string of the storage emulator.</summary>
    public string StorageConnectionString => _azurite!.GetConnectionString();

    /// <summary>Skips the calling test, with the reason, when the emulator is not available.</summary>
    public void SkipUnlessAvailable()
    {
        if (Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }
    }

    /// <summary>
    /// A new checkpoint container that says every partition was read to its end. The emulator creates event hubs only at start-up, so tests
    /// share them; this is what keeps the events of one test from the next.
    /// </summary>
    /// <param name="hub">The event hub.</param>
    /// <param name="consumerGroup">The consumer group.</param>
    /// <returns>The container.</returns>
    public async Task<BlobContainerClient> CheckpointsAtTheEndAsync(string hub, string consumerGroup)
    {
        var container = new BlobContainerClient(StorageConnectionString, "t-" + Guid.NewGuid().ToString("N"));
        await container.CreateAsync();
        var store = new BlobCheckpointStore(container);
        await using var producer = new EventHubProducerClient(ConnectionString, hub);
        foreach (var partition in await producer.GetPartitionIdsAsync())
        {
            var properties = await producer.GetPartitionPropertiesAsync(partition);
            if (!properties.IsEmpty)
            {
                await store.UpdateCheckpointAsync(
                    producer.FullyQualifiedNamespace, hub, consumerGroup, partition, "test",
                    new CheckpointPosition(properties.LastEnqueuedOffsetString, properties.LastEnqueuedSequenceNumber), default);
            }
        }

        return container;
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(AcceptVariable), "Y", StringComparison.Ordinal))
        {
            Unavailable = $"The Event Hubs emulator tests are opt-in. Set {AcceptVariable}=Y to accept the licence terms of the Event Hubs emulator image and run it in Docker.";
            return;
        }

        try
        {
            _network = new NetworkBuilder().Build();
            _azurite = new AzuriteBuilder(AzuriteImage)
                .WithNetwork(_network)
                .WithNetworkAliases("azurite")
                // The SDK moves faster than the image, which refuses a service API version it does not know.
                .WithCommand("--skipApiVersionCheck")
                .Build();
            _emulator = new EventHubsBuilder(EmulatorImage)
                .WithAcceptLicenseAgreement(true)
                .WithAzuriteContainer(_network, _azurite, "azurite")
                .WithConfigurationBuilder(EventHubsServiceConfiguration.Create()
                    .WithEntity(ConformanceHub, 2, ConformanceGroup)
                    .WithEntity(BehaviourHub, 4, BehaviourGroup))
                .Build();
            await _network.CreateAsync();
            await _azurite.StartAsync();
            await _emulator.StartAsync();
        }
        catch (Exception e)
        {
            Unavailable = "The Event Hubs emulator did not start (is Docker running Linux containers?): " + e.GetBaseException().Message;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_emulator is not null)
        {
            await _emulator.DisposeAsync();
        }

        if (_azurite is not null)
        {
            await _azurite.DisposeAsync();
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }
    }
}
