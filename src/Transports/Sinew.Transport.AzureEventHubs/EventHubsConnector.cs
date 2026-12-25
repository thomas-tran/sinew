using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Where the namespace is: a host name with a credential, or the connection string of the emulator.</summary>
internal sealed record EventHubsAddress(string? FullyQualifiedNamespace, TokenCredential? Credential, string? EmulatorConnectionString)
{
    // Record text would show the connection string.
    public override string ToString() => FullyQualifiedNamespace ?? "emulator";
}

/// <summary>The clients of the Azure SDK.</summary>
internal sealed class EventHubsConnector(EventHubsAddress address, BlobContainerClient? checkpoints, AzureEventHubsOptions options) : IEventHubsConnector
{
    public BlobContainerClient? Checkpoints => checkpoints;

    public EventHubProducerClient CreateProducer(string hub) => address.EmulatorConnectionString is { } connectionString
        ? new EventHubProducerClient(connectionString, hub)
        : new EventHubProducerClient(address.FullyQualifiedNamespace, hub, address.Credential);

    public PartitionReceiver CreateReader(string hub, string consumerGroup, string partition) => address.EmulatorConnectionString is { } connectionString
        ? new PartitionReceiver(consumerGroup, partition, EventPosition.Latest, connectionString, hub)
        : new PartitionReceiver(consumerGroup, partition, EventPosition.Latest, address.FullyQualifiedNamespace, hub, address.Credential);

    public IPartitionSource CreateSource(string hub, string consumerGroup, IPartitionListener listener)
    {
        var store = new BlobCheckpointStore(checkpoints);
        var processorOptions = new EventProcessorOptions
        {
            PrefetchCount = options.PrefetchCount,
            LoadBalancingUpdateInterval = options.LoadBalancingInterval,
            PartitionOwnershipExpirationInterval = options.PartitionOwnershipExpiration,
            DefaultStartingPosition = options.StartFrom == EventHubsStartPosition.Latest ? EventPosition.Latest : EventPosition.Earliest,
            TrackLastEnqueuedEventProperties = false,
        };
        return address.EmulatorConnectionString is { } connectionString
            ? new HubProcessor(listener, store, consumerGroup, connectionString, hub, processorOptions)
            : new HubProcessor(listener, store, consumerGroup, address.FullyQualifiedNamespace!, hub, address.Credential!, processorOptions);
    }
}
