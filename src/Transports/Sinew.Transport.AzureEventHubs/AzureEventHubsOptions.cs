using System;
using System.Collections.Generic;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Where a consumer group starts in a partition that has no checkpoint yet.</summary>
public enum EventHubsStartPosition
{
    /// <summary>With the oldest event the event hub still keeps, so a new consumer misses nothing that is retained.</summary>
    Earliest,

    /// <summary>
    /// With events that arrive after the partition is first read. Events sent before that, including while the first receiver starts, are
    /// never handled by this consumer group.
    /// </summary>
    Latest,
}

/// <summary>Settings for <see cref="AzureEventHubsTransport"/>.</summary>
/// <remarks>
/// A logical destination (the name given to <c>AddContract</c> and <c>Subscribe</c>) is the event hub of the same name unless it is mapped
/// with <see cref="Hub"/>. A consumer reads through the consumer group of the same name unless <see cref="ConsumerGroup"/> says otherwise.
/// </remarks>
public sealed class AzureEventHubsOptions
{
    private readonly List<HubMapping> _hubs = [];
    private readonly List<ConsumerGroupMapping> _groups = [];

    /// <summary>Where a consumer group starts in a partition without a checkpoint. Default <see cref="EventHubsStartPosition.Earliest"/>.</summary>
    public EventHubsStartPosition StartFrom { get; set; } = EventHubsStartPosition.Earliest;

    /// <summary>
    /// How often the position of each partition is saved to the checkpoint container. Default 5 seconds. A shorter interval repeats fewer
    /// events after a crash or when a partition moves to another instance, and costs more storage writes: one per partition with progress.
    /// </summary>
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most events of one partition the receiver holds that are not settled yet. Default 256. An event that waits for a retry keeps
    /// the checkpoint behind it, so this also bounds how many events are delivered again after a crash. When it is reached the partition is
    /// not read further until the oldest event is settled. It is the largest batch a batch subscription can collect.
    /// </summary>
    public int MaxUnsettledEvents { get; set; } = 256;

    /// <summary>
    /// How long an event waits after its handler failed before settling (the handler threw). Default 1 second. Without a wait an event that
    /// always fails would be delivered in a tight loop.
    /// </summary>
    public TimeSpan HandlerFailureDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The largest event the namespace accepts, in bytes, declared in the capabilities. Default 1 MiB (Standard, Premium and the emulator).
    /// Set 256 KiB for the Basic tier. The service counts headers and properties too.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 1024 * 1024;

    /// <summary>How many events the client fetches ahead per partition. Default 300. Lower it when events are large, because they are held in memory.</summary>
    public int PrefetchCount { get; set; } = 300;

    /// <summary>How often this instance renews its partitions and looks for ones to take over. Default 30 seconds.</summary>
    public TimeSpan LoadBalancingInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a partition stays assigned to an instance that no longer renews it, for example after a crash. Default 2 minutes. It must be
    /// at least twice <see cref="LoadBalancingInterval"/>.
    /// </summary>
    public TimeSpan PartitionOwnershipExpiration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Creates the checkpoint container when it is missing. Default <see langword="false"/>: a missing container fails startup. For
    /// development; the event hubs and consumer groups are never created.
    /// </summary>
    public bool CreateCheckpointContainer { get; set; }

    internal IReadOnlyList<HubMapping> Hubs => _hubs;

    internal IReadOnlyList<ConsumerGroupMapping> ConsumerGroups => _groups;

    /// <summary>Maps a destination to an event hub, and has it checked at startup.</summary>
    /// <param name="destination">The logical destination.</param>
    /// <param name="hubName">The event hub name, or <see langword="null"/> for the destination name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException">The name is not a valid event hub name.</exception>
    /// <exception cref="InvalidOperationException">The destination is already mapped.</exception>
    public AzureEventHubsOptions Hub(string destination, string? hubName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var hub = hubName ?? destination;
        EntityNames.RequireHub(hub, nameof(hubName));
        if (_hubs.Exists(h => string.Equals(h.Destination, destination, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Destination '{destination}' is already mapped to an event hub. A destination has one event hub.");
        }

        _hubs.Add(new HubMapping(destination, hub));
        return this;
    }

    /// <summary>
    /// Maps a consumer name to a consumer group, and has the group checked at startup. Each consumer needs a group of its own: two consumers
    /// in one group would share its partitions, and each would miss the events the other one gets.
    /// </summary>
    /// <param name="destination">The logical destination the consumer subscribes to.</param>
    /// <param name="consumer">The consumer name given to <c>Subscribe</c>.</param>
    /// <param name="consumerGroup">The consumer group name, for example <c>$Default</c>, or <see langword="null"/> for the consumer name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException">The name is not a valid consumer group name.</exception>
    /// <exception cref="InvalidOperationException">The consumer is already mapped for this destination.</exception>
    public AzureEventHubsOptions ConsumerGroup(string destination, string consumer, string? consumerGroup = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var group = consumerGroup ?? consumer;
        EntityNames.RequireConsumerGroup(group, nameof(consumerGroup));
        if (_groups.Exists(g => string.Equals(g.Destination, destination, StringComparison.Ordinal) && string.Equals(g.Consumer, consumer, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Consumer '{consumer}' of destination '{destination}' is already mapped to a consumer group.");
        }

        _groups.Add(new ConsumerGroupMapping(destination, consumer, group));
        return this;
    }
}

internal sealed record HubMapping(string Destination, string HubName);

internal sealed record ConsumerGroupMapping(string Destination, string Consumer, string GroupName);
