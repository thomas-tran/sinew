using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Creates the SDK clients of one namespace. It exists so the transport can run on a broker in memory.</summary>
internal interface IEventHubsConnector
{
    /// <summary>The checkpoint container, or <see langword="null"/> for a transport that only sends.</summary>
    BlobContainerClient? Checkpoints { get; }

    EventHubProducerClient CreateProducer(string hub);

    /// <summary>A reader that takes no ownership, to find out whether the consumer group can be opened.</summary>
    PartitionReceiver CreateReader(string hub, string consumerGroup, string partition);

    IPartitionSource CreateSource(string hub, string consumerGroup, IPartitionListener listener);
}

/// <summary>Reads the partitions that this instance owns in one consumer group and passes the events to an <see cref="IPartitionListener"/>.</summary>
internal interface IPartitionSource
{
    /// <summary>False when the loop that reads and balances partitions has ended.</summary>
    bool IsRunning { get; }

    Task StartAsync(CancellationToken ct);

    /// <summary>Stops reading and gives the partitions up.</summary>
    Task StopAsync(CancellationToken ct);

    Task SaveCheckpointAsync(string partition, CheckpointPosition position, CancellationToken ct);
}

/// <summary>What a <see cref="IPartitionSource"/> reports. No member throws, except for a cancelled token: an exception would end the partition.</summary>
internal interface IPartitionListener
{
    /// <summary>A partition was assigned to this instance and is about to be read from its checkpoint.</summary>
    PartitionPump Open(string partition);

    /// <summary>The partition is no longer read by the source that opened <paramref name="pump"/>.</summary>
    Task CloseAsync(PartitionPump pump);

    void Failed(Exception exception, string? partition, string operation);
}
