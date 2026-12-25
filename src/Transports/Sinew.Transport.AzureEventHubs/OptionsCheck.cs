using System;

namespace Sinew.Transport.AzureEventHubs;

internal static class OptionsCheck
{
    public static void Require(AzureEventHubsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Require(Enum.IsDefined(options.StartFrom), nameof(options.StartFrom), "must be Earliest or Latest");
        Require(options.CheckpointInterval > TimeSpan.Zero, nameof(options.CheckpointInterval), "must be positive");
        Require(options.MaxUnsettledEvents >= 1, nameof(options.MaxUnsettledEvents), "must be at least 1");
        Require(options.HandlerFailureDelay >= TimeSpan.Zero, nameof(options.HandlerFailureDelay), "cannot be negative");
        Require(options.MaxMessageBytes >= 1, nameof(options.MaxMessageBytes), "must be positive");
        Require(options.PrefetchCount >= 0, nameof(options.PrefetchCount), "cannot be negative");
        Require(options.LoadBalancingInterval > TimeSpan.Zero, nameof(options.LoadBalancingInterval), "must be positive");
        Require(
            options.PartitionOwnershipExpiration >= options.LoadBalancingInterval * 2, nameof(options.PartitionOwnershipExpiration),
            $"must be at least twice {nameof(options.LoadBalancingInterval)}, or an instance loses partitions between two renewals");
    }

    private static void Require(bool valid, string option, string rule)
    {
        if (!valid)
        {
            throw new ArgumentException($"{nameof(AzureEventHubsOptions)}.{option} {rule}.", nameof(option));
        }
    }
}
