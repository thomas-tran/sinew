using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>A store on a partition of its own, so tests share the container without sharing state.</summary>
internal sealed record TestStore(CosmosDbMessageStore Store, Container Container, CosmosDbStoreOptions Options, TimeProvider Time)
{
    public const string ContainerId = "messaging";

    public PartitionKey PartitionKey => new(Options.Partition);

    public static async Task<TestStore> CreateAsync(CosmosEmulatorFixture emulator, TimeProvider time, CancellationToken ct)
    {
        var options = new CosmosDbStoreOptions { Partition = "p-" + Guid.NewGuid().ToString("N") };
        await CosmosDbSchema.CreateIfNotExistsAsync(emulator.Database, ContainerId, options, ct: ct);
        return new TestStore(new CosmosDbMessageStore(emulator.Database.GetContainer(ContainerId), time, options), emulator.Database.GetContainer(ContainerId), options, time);
    }

    /// <summary>The same partition seen by another process: its own client, connections, session and sequence cache.</summary>
    public CosmosDbMessageStore InAnotherProcess(CosmosClient client, TimeProvider? time = null) =>
        new(client.GetContainer(Container.Database.Id, ContainerId), time ?? Time, Options);

    public async Task<IReadOnlyList<ClaimedOutboxMessage>> ClaimAllAsync(CancellationToken ct, long fence = 1000) =>
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay", fence, 1000, TimeSpan.FromMinutes(5)), ct);

    public OutboxMessage Message(string? id = null, int payloadBytes = 3) => new()
    {
        MessageId = id ?? "m-" + Guid.NewGuid().ToString("N"),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        Shard = 0,
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[payloadBytes],
        PayloadHash = new byte[] { 1 },
        DueAt = Time.GetUtcNow(),
    };

    public static async Task CommitAsync(CosmosDbMessageStore store, Func<CosmosDbStoreTransaction, Task> work, CancellationToken ct)
    {
        await using var tx = (CosmosDbStoreTransaction)await store.BeginTransactionAsync(ct);
        await work(tx);
        await tx.CommitAsync(ct);
    }
}
