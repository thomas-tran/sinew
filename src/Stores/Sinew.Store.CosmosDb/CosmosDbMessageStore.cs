using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// The message store on Azure Cosmos DB for NoSQL: outbox, inbox, sagas, quarantine, idempotency receipts, recurring schedules and
/// leases as documents of one logical partition. Create it with
/// <see cref="CosmosDbMessagingRegistration"/>.
/// </summary>
/// <remarks>
/// Outbox rows are numbered in commit order from one document, so commits that stage messages run one after another across all processes
/// that share the partition. The account needs a single write region and session consistency or stronger.
/// </remarks>
public sealed class CosmosDbMessageStore : IMessageStore, ILeaseStore, IRetentionStore, IOutboxBacklogStore, IStoreClock, IOutboxQuarantineStore
{
    private const int MaxRounds = 20;
    private const int MaxFailureLength = 1024;
    private const int MaxParallelWrites = 10;

    private static readonly TimeSpan ReachableFor = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstWait = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(100);

    private readonly TimeProvider _time;
    private long _reachedAt;
    private bool _reached;

    internal CosmosDbMessageStore(Container container, TimeProvider time, CosmosDbStoreOptions options, CosmosDbTelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        Options = options.Validated();
        _time = time;
        Telemetry = telemetry ?? new CosmosDbTelemetry();
        Partition = new CosmosPartition(container, Options);
        Locks = new LockTable(Partition, time, Options.LockDuration);
        Committer = new Committer(Partition, Telemetry);
    }

    /// <inheritdoc />
    public ILeaseStore Leases => this;

    internal CosmosDbStoreOptions Options { get; }

    internal CosmosPartition Partition { get; }

    internal LockTable Locks { get; }

    internal Committer Committer { get; }

    internal CosmosDbTelemetry Telemetry { get; }

    internal TimeSpan LockDuration => Options.LockDuration;

    internal DateTimeOffset Now => _time.GetUtcNow();

    /// <inheritdoc />
    /// <remarks>
    /// Nothing is sent until the first operation, except that a store that has not been reached for ten seconds is asked for one
    /// document, so a health check that opens a transaction sees an outage.
    /// </remarks>
    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Volatile.Read(ref _reached) || _time.GetElapsedTime(Volatile.Read(ref _reachedAt)) >= ReachableFor)
        {
            await Partition.ReadAsync<SequenceDocument>(DocumentId.Sequence, ct).ConfigureAwait(false);
            Volatile.Write(ref _reachedAt, _time.GetTimestamp());
            Volatile.Write(ref _reached, true);
        }

        return new CosmosDbStoreTransaction(this);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentOutOfRangeException.ThrowIfLessThan(claim.BatchSize, 1);

        // Another claimer can take every row this one found. An empty answer means there is nothing to claim, so look again then.
        for (var round = 0; round < MaxRounds; round++)
        {
            var now = Now;
            var candidates = await Partition.QueryAsync<OutboxDocument>(ClaimQuery(claim, now), ct).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return [];
            }

            var operationId = NewOperationId();
            PatchOperation[] take =
            [
                PatchOperation.Set("/claimUntil", StoreTime.Text(now + claim.ClaimTtl)),
                PatchOperation.Set("/claimFence", claim.Fence),
                PatchOperation.Set("/claimOwner", claim.Owner),
                PatchOperation.Set("/operationId", operationId),
            ];
            var claimed = await PatchAsync(candidates, static row => row.Id, row => (take, PatchCondition.Version(row.ETag!)), operationId, ct).ConfigureAwait(false);
            if (claimed.Count > 0)
            {
                return claimed.OrderBy(static row => row.Sequence).Select(static row => row.ToClaimed()).ToList();
            }

            await Backoff.WaitAsync(round, FirstWait, LongestWait, ct).ConfigureAwait(false);
        }

        return [];
    }

    /// <inheritdoc />
    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return SettleAsync(rows.Select(static row => (DocumentId.Outbox(row.Message.Tenant, row.Message.MessageId), row.Sequence)), fence, Sent(), ct);
    }

    /// <inheritdoc />
    public async ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        return await SettleAsync(await FindClaimedAsync(messageIds, fence, ct).ConfigureAwait(false), fence, Sent(), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(failure);
        return SettleAsync(rows.Select(static row => (DocumentId.Outbox(row.Message.Tenant, row.Message.MessageId), row.Sequence)), fence, Released(failure), ct);
    }

    /// <inheritdoc />
    public async ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentNullException.ThrowIfNull(failure);
        return await SettleAsync(await FindClaimedAsync(messageIds, fence, ct).ConfigureAwait(false), fence, Released(failure), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        var transaction = new CosmosDbStoreTransaction(this);
        await using (transaction.ConfigureAwait(false))
        {
            if (!await transaction.DeleteClaimedAsync(row, fence, ct).ConfigureAwait(false))
            {
                return false;
            }

            if (!await transaction.AddQuarantineAsync(entry, ct).ConfigureAwait(false)
                && !await transaction.AddQuarantineAsync(entry with { MessageId = null }, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The quarantine record was not written, so the outbox row stays where it is.");
            }

            try
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (ClaimLostException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<OutboxReleaseOutcome> ReleaseQuarantinedOutboxAsync(string quarantineId, OutboxMessage message, string releasedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var transaction = new CosmosDbStoreTransaction(this);
        await using (transaction.ConfigureAwait(false))
        {
            if (!await transaction.ResolveQuarantineAsync(quarantineId, QuarantineStatus.Replayed, releasedBy, null, ct).ConfigureAwait(false))
            {
                return OutboxReleaseOutcome.NotActive;
            }

            await transaction.StageAsync(message, ct).ConfigureAwait(false);
            try
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return OutboxReleaseOutcome.Released;
            }
            catch (MessageIdInUseException)
            {
                return OutboxReleaseOutcome.MessageIdInUse;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => DeleteAsync(
        "c.status = @value AND c.purgeAfter <= @limit", DocumentType.Saga, (int)SagaStatus.Completed, Now, maxRecords, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteAsync("c.sentAt < @limit", DocumentType.Outbox, null, Before(minAge), maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteAsync("c.handledAt < @limit", DocumentType.Inbox, null, Before(minAge), maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteAsync("c.resolvedAt < @limit", DocumentType.Quarantine, null, Before(minAge), maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct) =>
        DeleteAsync("c.expiresAt <= @limit", DocumentType.Receipt, null, Now, maxRows, ct);

    /// <inheritdoc />
    /// <remarks>Counting reads the index entries of every waiting row, so a large backlog costs more request units than a small one.</remarks>
    public async ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
    {
        const string waiting = "FROM c WHERE c.sinewType = @type AND IS_DEFINED(c.claimKey) AND c.dueAt <= @now AND c.heldUntil <= @now";
        var now = StoreTime.Text(Now);
        var count = await Partition.QueryAsync<long>(Query("SELECT VALUE COUNT(1) " + waiting), ct).ConfigureAwait(false);
        var pending = count.Sum();
        if (pending == 0)
        {
            return new OutboxBacklog(0, null);
        }

        var oldest = await Partition.QueryAsync<string>(Query("SELECT TOP 1 VALUE c.dueAt " + waiting + " ORDER BY c.dueAt"), ct).ConfigureAwait(false);
        return new OutboxBacklog(pending, oldest.Count == 0 ? null : StoreTime.Parse(oldest[0]));

        QueryDefinition Query(string text) => new QueryDefinition(text).WithParameter("@type", DocumentType.Outbox).WithParameter("@now", now);
    }

    /// <inheritdoc />
    public async ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct)
    {
        var milliseconds = await Partition.QueryAsync<long>(new QueryDefinition("SELECT VALUE GetCurrentTimestamp()"), ct).ConfigureAwait(false);
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Single());
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var id = DocumentId.Lease(resource);
        var current = await Partition.ReadAsync<LeaseDocument>(id, ct).ConfigureAwait(false);
        var now = Now;
        if (current is not null && current.ExpiresAt > now)
        {
            return null;
        }

        return await WriteLeaseAsync(new LeaseDocument
        {
            Id = id,
            Resource = resource,
            Owner = owner,
            Token = (current?.Token ?? 0) + 1,
            ExpiresAt = now + ttl,
            OperationId = NewOperationId(),
        }, current?.ETag, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var current = await ReadHeldAsync(lease, ct).ConfigureAwait(false);
        var now = Now;
        if (current is null || current.ExpiresAt <= now)
        {
            return null;
        }

        return await WriteLeaseAsync(Next(current, now + ttl), current.ETag, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);

        // The document stays, so the next owner gets a higher token.
        if (await ReadHeldAsync(lease, ct).ConfigureAwait(false) is { } current)
        {
            await Partition.TryReplaceAsync(Next(current, Now), current.ETag!, ct).ConfigureAwait(false);
        }
    }

    private static string NewOperationId() => Guid.NewGuid().ToString("N");

    private static LeaseDocument Next(LeaseDocument lease, DateTimeOffset expiresAt) => new()
    {
        Id = lease.Id,
        Resource = lease.Resource,
        Owner = lease.Owner,
        Token = lease.Token,
        ExpiresAt = expiresAt,
        OperationId = NewOperationId(),
    };

    private static QueryDefinition ClaimQuery(OutboxClaim claim, DateTimeOffset now)
    {
        var prefix = OutboxDocument.ClaimKeyPrefix(claim.Shard);
        return new QueryDefinition(
                "SELECT TOP @max * FROM c WHERE c.sinewType = @type AND c.claimKey >= @first AND c.claimKey < @end AND c.dueAt <= @now"
                + " AND c.heldUntil <= @now AND (c.claimUntil <= @now OR c.claimFence < @fence) ORDER BY c.claimKey")
            .WithParameter("@max", claim.BatchSize)
            .WithParameter("@type", DocumentType.Outbox)
            .WithParameter("@first", prefix)
            .WithParameter("@end", prefix[..^1] + ';')
            .WithParameter("@now", StoreTime.Text(now))
            .WithParameter("@fence", claim.Fence);
    }

    private PatchOperation[] Sent() => [PatchOperation.Set("/sentAt", StoreTime.Text(Now)), PatchOperation.Remove("/claimKey")];

    private PatchOperation[] Released(string failure) =>
    [
        PatchOperation.Set("/claimUntil", StoreTime.Text(Now)),
        PatchOperation.Increment("/attempts", 1),
        PatchOperation.Set("/lastError", failure.Length <= MaxFailureLength ? failure : failure[..MaxFailureLength]),
    ];

    private DateTimeOffset Before(TimeSpan minAge)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minAge, TimeSpan.Zero);
        return Now - minAge;
    }

    private async Task<List<(string Id, long Sequence)>> FindClaimedAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        if (messageIds.Count == 0)
        {
            return [];
        }

        var rows = await Partition.QueryAsync<OutboxDocument>(
            new QueryDefinition("SELECT * FROM c WHERE c.sinewType = @type AND IS_DEFINED(c.claimKey) AND c.claimFence = @fence AND ARRAY_CONTAINS(@ids, c.messageId)")
                .WithParameter("@type", DocumentType.Outbox)
                .WithParameter("@fence", fence)
                .WithParameter("@ids", messageIds.ToArray()),
            ct).ConfigureAwait(false);
        return rows.Select(static row => (row.Id, row.Sequence)).ToList();
    }

    private async ValueTask<int> SettleAsync(IEnumerable<(string Id, long Sequence)> rows, long fence, PatchOperation[] change, CancellationToken ct)
    {
        var operationId = NewOperationId();
        PatchOperation[] operations = [.. change, PatchOperation.Set("/operationId", operationId)];
        var settled = await PatchAsync(rows.ToList(), static row => row.Id, row => (operations, PatchCondition.ClaimedBy(row.Sequence, fence)), operationId, ct).ConfigureAwait(false);
        return settled.Count;
    }

    /// <summary>Patches each row whose condition holds, in batches, and returns those rows. One row that changed does not stop the others.</summary>
    private async Task<List<T>> PatchAsync<T>(
        List<T> rows, Func<T, string> id, Func<T, (PatchOperation[] Operations, PatchCondition Condition)> patch, string operationId, CancellationToken ct)
    {
        var patched = new List<T>(rows.Count);
        foreach (var chunk in rows.Chunk(Committer.MaxOperations))
        {
            if (await TryBatchAsync(chunk.Select(row => CosmosPartition.Patch(id(row), patch(row).Operations, patch(row).Condition)), ct).ConfigureAwait(false))
            {
                patched.AddRange(chunk);
                continue;
            }

            var results = await EachAsync(chunk, async row =>
                await Partition.TryPatchAsync(id(row), patch(row).Operations, patch(row).Condition, ct).ConfigureAwait(false) is not null
                || (await Partition.ReadAsync<OutboxDocument>(id(row), ct).ConfigureAwait(false))?.OperationId == operationId).ConfigureAwait(false);
            patched.AddRange(chunk.Where((_, index) => results[index]));
        }

        return patched;
    }

    private async ValueTask<int> DeleteAsync(string condition, string type, int? value, DateTimeOffset limit, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        var query = new QueryDefinition($"SELECT TOP @max c.id, c._etag FROM c WHERE c.sinewType = @type AND {condition}")
            .WithParameter("@max", maxRows)
            .WithParameter("@type", type)
            .WithParameter("@limit", StoreTime.Text(limit));
        if (value is not null)
        {
            query = query.WithParameter("@value", value);
        }

        for (var round = 0; round < MaxRounds; round++)
        {
            var rows = await Partition.QueryAsync<DocumentVersion>(query, ct).ConfigureAwait(false);
            var deleted = 0;
            foreach (var chunk in rows.Chunk(Committer.MaxOperations))
            {
                deleted += await TryBatchAsync(chunk.Select(static row => CosmosPartition.Delete(row.Id, row.ETag)), ct).ConfigureAwait(false)
                    ? chunk.Length
                    : (await EachAsync(chunk, row => Partition.TryDeleteAsync(row.Id, row.ETag, ct)).ConfigureAwait(false)).Count(static done => done);
            }

            if (deleted > 0 || rows.Count == 0)
            {
                return deleted;
            }

            await Backoff.WaitAsync(round, FirstWait, LongestWait, ct).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>Applies the operations together. <see langword="false"/> when one conflicts or the answer was lost: then each must be tried alone.</summary>
    private async Task<bool> TryBatchAsync(IEnumerable<Action<TransactionalBatch>> operations, CancellationToken ct)
    {
        try
        {
            var result = await Partition.ExecuteAsync(operations, ct).ConfigureAwait(false);
            return result.Succeeded || result.IsConflict
                ? result.Succeeded
                : throw CosmosPartition.Failure(result.Status, 0, result.ActivityId, 0, "write a batch");
        }
        catch (Exception exception) when (CosmosPartition.IsOutcomeUnknown(exception, ct))
        {
            return false;
        }
    }

    private static async Task<bool[]> EachAsync<T>(T[] rows, Func<T, Task<bool>> write)
    {
        var results = new List<bool>(rows.Length);
        foreach (var group in rows.Chunk(MaxParallelWrites))
        {
            results.AddRange(await Task.WhenAll(group.Select(write)).ConfigureAwait(false));
        }

        return [.. results];
    }

    private async Task<LeaseDocument?> ReadHeldAsync(Lease lease, CancellationToken ct)
    {
        var current = await Partition.ReadAsync<LeaseDocument>(DocumentId.Lease(lease.Resource), ct).ConfigureAwait(false);
        return current is not null && current.Owner == lease.Owner && current.Token == lease.FencingToken ? current : null;
    }

    private async Task<Lease?> WriteLeaseAsync(LeaseDocument lease, string? etag, CancellationToken ct)
    {
        var written = etag is null
            ? await Partition.TryCreateAsync(lease, ct).ConfigureAwait(false)
            : await Partition.TryReplaceAsync(lease, etag, ct).ConfigureAwait(false);

        // The client repeats a request whose response was lost, and then conflicts with the lease its first request wrote.
        return written is not null || (await Partition.ReadAsync<LeaseDocument>(lease.Id, ct).ConfigureAwait(false))?.OperationId == lease.OperationId
            ? new Lease(lease.Resource, lease.Owner, lease.Token, lease.ExpiresAt)
            : null;
    }
}
