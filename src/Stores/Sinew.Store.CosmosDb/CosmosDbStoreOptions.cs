using System;
using System.Linq;

namespace Sinew.Store.CosmosDb;

/// <summary>Where the store keeps its documents, and how long a crashed instance can hold up another.</summary>
public sealed class CosmosDbStoreOptions
{
    private static readonly TimeSpan MaxLockDuration = TimeSpan.FromDays(1);

    /// <summary>
    /// The partition key value of every document of the store. Default <c>sinew</c>. One transaction is one transactional batch, and a
    /// batch writes one logical partition, so your own documents join it only when they have the same partition key value. A logical
    /// partition holds 20 GB and serves 10,000 request units per second.
    /// </summary>
    public string Partition { get; set; } = "sinew";

    /// <summary>The partition key path of the container: one top-level property. Default <c>/pk</c>.</summary>
    public string PartitionKeyPath { get; set; } = "/pk";

    /// <summary>
    /// How long an open transaction keeps others from handling the same message, idempotency key, schedule or quarantine record.
    /// Default one minute, at most one day. A transaction may take longer: it fails at commit only if another one took over meanwhile.
    /// After a crash the same message waits this long.
    /// </summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromMinutes(1);

    internal string PartitionKeyProperty => PartitionKeyPath[1..];

    internal CosmosDbStoreOptions Validated()
    {
        if (string.IsNullOrEmpty(Partition))
        {
            throw new ArgumentException($"{nameof(CosmosDbStoreOptions)}.{nameof(Partition)} is empty. Set the partition key value of the store's documents.");
        }

        if (PartitionKeyPath is not ['/', _, ..] || PartitionKeyPath.AsSpan(1).IndexOfAny('/', '"', '\\') >= 0)
        {
            throw new ArgumentException($"{nameof(CosmosDbStoreOptions)}.{nameof(PartitionKeyPath)} must name one top-level property, for example /pk.");
        }

        if (PartitionKeyProperty[0] == '_' || StoreDocuments.PropertyNames.Contains(PartitionKeyProperty))
        {
            throw new ArgumentException($"{nameof(CosmosDbStoreOptions)}.{nameof(PartitionKeyPath)} names a property the store's documents already use. Choose another partition key path.");
        }

        if (LockDuration <= TimeSpan.Zero || LockDuration > MaxLockDuration)
        {
            throw new ArgumentException($"{nameof(CosmosDbStoreOptions)}.{nameof(LockDuration)} must be longer than zero and at most one day.");
        }

        return new CosmosDbStoreOptions { Partition = Partition, PartitionKeyPath = PartitionKeyPath, LockDuration = LockDuration };
    }
}
