using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>An outbox row as staged: the stored envelope header and payload bytes, which the relay sends unchanged.</summary>
public sealed record OutboxMessage
{
    /// <summary>The message ID, assigned at staging and never regenerated.</summary>
    public required string MessageId { get; init; }

    /// <summary>The tenant, or <see langword="null"/> without tenancy. Stored as the empty string.</summary>
    public string? Tenant { get; init; }

    /// <summary>The wire name.</summary>
    public required string MessageType { get; init; }

    /// <summary>The contract version.</summary>
    public required int ContractVersion { get; init; }

    /// <summary>The logical transport destination.</summary>
    public required string Destination { get; init; }

    /// <summary>The resolved topic.</summary>
    public string? Topic { get; init; }

    /// <summary>The ordering key. Rows with one key share a shard.</summary>
    public string? OrderingKey { get; init; }

    /// <summary>The shard that sends this row. Fixed at staging.</summary>
    public int Shard { get; init; }

    /// <summary>The stored envelope header bytes (<see cref="EnvelopeFormat"/>).</summary>
    public required ReadOnlyMemory<byte> Envelope { get; init; }

    /// <summary>The payload bytes, sent unchanged.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>The XxHash128 of <see cref="Payload"/>.</summary>
    public required ReadOnlyMemory<byte> PayloadHash { get; init; }

    /// <summary>The time from which the relay may send the row.</summary>
    public required DateTimeOffset DueAt { get; init; }
}

/// <summary>An outbox row claimed by a relay worker.</summary>
/// <param name="Message">The row.</param>
/// <param name="Sequence">The sequence the store assigned when the staging transaction committed; rows of one shard are sent in this order. Sequence order is commit order.</param>
/// <param name="Attempts">How many sends of this row failed before.</param>
public sealed record ClaimedOutboxMessage(OutboxMessage Message, long Sequence, int Attempts);

/// <summary>A request to claim due outbox rows of one shard.</summary>
/// <param name="Shard">The shard.</param>
/// <param name="Owner">The claiming relay instance.</param>
/// <param name="Fence">The shard lease's fencing token. Rows claimed under an older fence are adopted at once.</param>
/// <param name="BatchSize">The most rows to claim.</param>
/// <param name="ClaimTtl">How long the claim holds before another worker may take the rows.</param>
public sealed record OutboxClaim(int Shard, string Owner, long Fence, int BatchSize, TimeSpan ClaimTtl);

/// <summary>A consumer's record that it handled a message.</summary>
/// <param name="Tenant">The tenant, or <see langword="null"/>.</param>
/// <param name="Consumer">The consumer name; one message is handled once per consumer.</param>
/// <param name="MessageId">The message ID.</param>
/// <param name="PayloadHash">The hash of the received payload bytes.</param>
/// <param name="ReplaceOnConflict">
/// When the ID was seen with a different payload, store the new hash and report <see cref="InboxOutcome.Replaced"/> instead of
/// <see cref="InboxOutcome.IdConflict"/>. The replacement commits or rolls back with the transaction.
/// </param>
public sealed record InboxEntry(string? Tenant, string Consumer, string MessageId, ReadOnlyMemory<byte> PayloadHash, bool ReplaceOnConflict = false);

/// <summary>The result of recording a message in the inbox.</summary>
public enum InboxOutcome
{
    /// <summary>First time: the handler runs and its effects commit with this record.</summary>
    Recorded,

    /// <summary>Seen before with the same payload: skip the handler.</summary>
    Duplicate,

    /// <summary>Seen before with a different payload: a producer reused the ID.</summary>
    IdConflict,

    /// <summary>Seen before with a different payload and the entry allowed replacing it: the stored hash is now the new one and the handler runs.</summary>
    Replaced,
}

/// <summary>Identifies one saga instance. Two tenants with the same correlation value never share an instance.</summary>
/// <param name="Tenant">The tenant, or <see langword="null"/>.</param>
/// <param name="SagaType">The saga type name.</param>
/// <param name="CorrelationId">The correlation value, normalized to a string.</param>
public readonly record struct SagaKey(string? Tenant, string SagaType, string CorrelationId);

/// <summary>Whether a saga instance still accepts work.</summary>
public enum SagaStatus
{
    /// <summary>Running.</summary>
    Active,

    /// <summary>Finished; kept as a tombstone so late messages are handled until <see cref="SagaRecord.PurgeAfter"/>.</summary>
    Completed,
}

/// <summary>The stored form of a saga instance.</summary>
public sealed record SagaRecord
{
    /// <summary>The instance key.</summary>
    public required SagaKey Key { get; init; }

    /// <summary>The instance ID.</summary>
    public required Guid Id { get; init; }

    /// <summary>The version loaded. The store writes <c>expectedVersion + 1</c> on update.</summary>
    public required int Version { get; init; }

    /// <summary>The status.</summary>
    public SagaStatus Status { get; init; }

    /// <summary>The state's schema version, for rolling upgrades.</summary>
    public int StateSchemaVersion { get; init; } = 1;

    /// <summary>The serialized state, stored and returned byte for byte.</summary>
    public required ReadOnlyMemory<byte> State { get; init; }

    /// <summary>The most recent message IDs handled, oldest first.</summary>
    public IReadOnlyList<string> RecentMessageIds { get; init; } = [];

    /// <summary>The ID of the scheduled timeout message, when one is pending.</summary>
    public string? TimeoutId { get; init; }

    /// <summary>Incremented to invalidate an earlier timeout.</summary>
    public int TimeoutGeneration { get; init; }

    /// <summary>When the saga completed.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>When the tombstone may be purged.</summary>
    public DateTimeOffset? PurgeAfter { get; init; }
}

/// <summary>Thrown when a saga insert finds the key taken, or an update finds a different version. The caller reloads and retries.</summary>
public sealed class SagaConflictException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="key">The saga instance.</param>
    /// <param name="message">What conflicted.</param>
    public SagaConflictException(SagaKey key, string message)
        : base(message)
    {
        Key = key;
    }

    /// <summary>The saga instance.</summary>
    public SagaKey Key { get; }
}

/// <summary>A lease on a named resource, with a fencing token that grows with every new acquisition.</summary>
/// <param name="Resource">The resource name, for example <c>relay:orders:0</c>.</param>
/// <param name="Owner">The holder.</param>
/// <param name="FencingToken">Strictly increasing per resource across acquisitions; a renewal keeps it.</param>
/// <param name="ExpiresAt">When the lease lapses unless renewed.</param>
public sealed record Lease(string Resource, string Owner, long FencingToken, DateTimeOffset ExpiresAt);

/// <summary>Leases with fencing tokens, in the same database as the outbox so fencing checks run in the same statement.</summary>
public interface ILeaseStore
{
    /// <summary>Acquires the lease if it is free or expired. A new acquisition always gets a larger token.</summary>
    /// <param name="resource">The resource.</param>
    /// <param name="owner">The would-be holder.</param>
    /// <param name="ttl">How long the lease lasts.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The lease, or <see langword="null"/> when someone else holds it.</returns>
    ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct);

    /// <summary>Extends a lease the caller still holds. The token does not change.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="ttl">The new lifetime from now.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The renewed lease, or <see langword="null"/> when it expired or was taken over.</returns>
    ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct);

    /// <summary>Expires the lease now. The token history is kept so the next token is larger.</summary>
    /// <param name="lease">The lease.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask ReleaseAsync(Lease lease, CancellationToken ct);
}

/// <summary>
/// The message store: everything the framework commits atomically with business data. Time decisions use the
/// <see cref="TimeProvider"/> the store was created with, so tests control them.
/// </summary>
public interface IMessageStore
{
    /// <summary>The lease store for relay shards.</summary>
    ILeaseStore Leases { get; }

    /// <summary>Starts a transaction. Disposing it without committing rolls back every write made through it.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The transaction.</returns>
    ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct);

    /// <summary>Claims due rows of one shard in sequence order, adopting rows claimed under an older fence. Sequence order is the order in which
    /// the staging transactions committed, whatever order they staged in, and a row becomes claimable only once its transaction has
    /// committed. So a claim never returns a row with a lower sequence than a row an earlier claim of the shard returned, except a row
    /// that was not yet due then, or one released or whose claim expired.</summary>
    /// <param name="claim">The claim.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The claimed rows, in sequence order.</returns>
    ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct);

    /// <summary>
    /// Marks every unsent row with one of these message IDs and this fence sent. A message ID is unique only within its tenant, and fences
    /// are numbered per shard, so this can mark a row that another tenant staged with the same ID. The relay calls
    /// <see cref="MarkSentAsync(IReadOnlyList{ClaimedOutboxMessage}, long, CancellationToken)"/> instead.
    /// </summary>
    /// <param name="messageIds">The rows.</param>
    /// <param name="fence">The fence the rows were claimed under.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were marked.</returns>
    ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct);

    /// <summary>
    /// Releases every unsent row with one of these message IDs and this fence, and counts the failed attempt. Like
    /// <see cref="MarkSentAsync(IReadOnlyList{string}, long, CancellationToken)"/> it can match another tenant's row with the same ID. The
    /// relay calls <see cref="ReleaseOutboxAsync(IReadOnlyList{ClaimedOutboxMessage}, long, string, CancellationToken)"/> instead.
    /// </summary>
    /// <param name="messageIds">The rows.</param>
    /// <param name="fence">The fence the rows were claimed under.</param>
    /// <param name="failure">A short, non-sensitive description of the failure.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were released.</returns>
    ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct);

    /// <summary>
    /// Marks claimed rows sent. Each row is matched by its <see cref="ClaimedOutboxMessage.Sequence"/>, which is unique in the store, and
    /// must still be unsent and hold <paramref name="fence"/>, so a row adopted by a newer owner, a row of another shard and another
    /// tenant's row with the same message ID are not touched.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="MarkSentAsync(IReadOnlyList{string}, long, CancellationToken)"/> with the rows' message
    /// IDs, so a store written before this overload keeps working, with that overload's weakness. A store implements this one.
    /// </remarks>
    /// <param name="rows">The rows, as <see cref="ClaimOutboxAsync"/> returned them.</param>
    /// <param name="fence">The fence the rows were claimed under.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were marked: the number given, or fewer when the lease was lost.</returns>
    ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return MarkSentAsync(rows.Select(r => r.Message.MessageId).ToArray(), fence, ct);
    }

    /// <summary>
    /// Releases claimed rows the broker did not accept so they can be claimed at once, and counts the failed attempt. Rows are matched as
    /// <see cref="MarkSentAsync(IReadOnlyList{ClaimedOutboxMessage}, long, CancellationToken)"/> matches them.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="ReleaseOutboxAsync(IReadOnlyList{string}, long, string, CancellationToken)"/> with the
    /// rows' message IDs. A store implements this one.
    /// </remarks>
    /// <param name="rows">The rows, as <see cref="ClaimOutboxAsync"/> returned them.</param>
    /// <param name="fence">The fence the rows were claimed under.</param>
    /// <param name="failure">A short, non-sensitive description of the failure.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were released: the number given, or fewer when the lease was lost.</returns>
    ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return ReleaseOutboxAsync(rows.Select(r => r.Message.MessageId).ToArray(), fence, failure, ct);
    }

    /// <summary>Deletes completed saga records whose purge time has passed.</summary>
    /// <param name="maxRecords">The most records to delete.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many records were deleted.</returns>
    ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct);
}

/// <summary>One store transaction. Every write joins it, so outbox rows, inbox records and saga state commit together or not at all.</summary>
public interface IStoreTransaction : IAsyncDisposable
{
    /// <summary>Writes an outbox row.</summary>
    /// <param name="message">The row.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask StageAsync(OutboxMessage message, CancellationToken ct);

    /// <summary>Cancels a staged message that has not been claimed yet. Idempotent.</summary>
    /// <param name="messageId">The message ID.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="true"/> when a row was removed; <see langword="false"/> when none was found or it is already claimed.</returns>
    ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct);

    /// <summary>Records that a consumer handles a message. A concurrent duplicate waits for this transaction to end, then sees its outcome.</summary>
    /// <param name="entry">The record.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Whether this is the first time, a duplicate, or an ID reused with a different payload.</returns>
    ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct);

    /// <summary>Loads a saga instance, including completed tombstones.</summary>
    /// <param name="key">The instance key.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The record, or <see langword="null"/>.</returns>
    ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct);

    /// <summary>Inserts a new saga instance. Throws <see cref="SagaConflictException"/> when the key exists.</summary>
    /// <param name="record">The record, with <see cref="SagaRecord.Version"/> zero.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct);

    /// <summary>Updates a saga instance and writes <c>expectedVersion + 1</c>. Throws <see cref="SagaConflictException"/> on a version mismatch.</summary>
    /// <param name="record">The new content.</param>
    /// <param name="expectedVersion">The version that was loaded.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct);

    /// <summary>Commits every write. A saga conflict found at commit throws <see cref="SagaConflictException"/> and nothing is applied.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask CommitAsync(CancellationToken ct);
}
