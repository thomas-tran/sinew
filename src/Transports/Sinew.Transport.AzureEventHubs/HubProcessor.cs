using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>A partition and the pump that delivers its events. The SDK makes a new one each time the partition is assigned.</summary>
internal sealed class PumpedPartition : EventProcessorPartition
{
    public PartitionPump? Pump { get; set; }
}

/// <summary>The SDK's partition reader and load balancer. It only passes events and changes of ownership on.</summary>
internal sealed class HubProcessor : PluggableCheckpointStoreEventProcessor<PumpedPartition>, IPartitionSource
{
    private const int MaxBatch = 100;

    private readonly IPartitionListener _listener;

    public HubProcessor(
        IPartitionListener listener, CheckpointStore store, string consumerGroup, string fullyQualifiedNamespace, string hub, TokenCredential credential, EventProcessorOptions options)
        : base(store, MaxBatch, consumerGroup, fullyQualifiedNamespace, hub, credential, options)
    {
        _listener = listener;
        EnableBatchTracing = false;
    }

    public HubProcessor(IPartitionListener listener, CheckpointStore store, string consumerGroup, string emulatorConnectionString, string hub, EventProcessorOptions options)
        : base(store, MaxBatch, consumerGroup, emulatorConnectionString, hub, options)
    {
        _listener = listener;
        EnableBatchTracing = false;
    }

    public Task StartAsync(CancellationToken ct) => StartProcessingAsync(ct);

    public Task StopAsync(CancellationToken ct) => StopProcessingAsync(ct);

    public Task SaveCheckpointAsync(string partition, CheckpointPosition position, CancellationToken ct) => UpdateCheckpointAsync(partition, position, ct);

    protected override Task OnInitializingPartitionAsync(PumpedPartition partition, CancellationToken cancellationToken)
    {
        partition.Pump = _listener.Open(partition.PartitionId);
        return Task.CompletedTask;
    }

    protected override async Task OnProcessingEventBatchAsync(IEnumerable<EventData> events, PumpedPartition partition, CancellationToken cancellationToken) =>
        await partition.Pump!.AcceptAsync(events, cancellationToken).ConfigureAwait(false);

    // The partition may stop before it was initialised, and then has no pump.
    protected override Task OnPartitionProcessingStoppedAsync(PumpedPartition partition, ProcessingStoppedReason reason, CancellationToken cancellationToken) =>
        partition.Pump is { } pump ? _listener.CloseAsync(pump) : Task.CompletedTask;

    protected override Task OnProcessingErrorAsync(Exception exception, PumpedPartition? partition, string operationDescription, CancellationToken cancellationToken)
    {
        _listener.Failed(exception, partition?.PartitionId, operationDescription);
        return Task.CompletedTask;
    }
}
