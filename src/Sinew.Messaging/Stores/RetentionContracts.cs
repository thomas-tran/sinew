using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Deletes the rows a message store keeps only for a while: outbox rows already sent, inbox records past the dedupe window, resolved
/// quarantine records and idempotency receipts past their expiry. Implemented by the <see cref="IMessageStore"/> itself and tested
/// with <c>is</c>, so a store adds it without breaking its existing implementation, like <see cref="IQuarantineTransaction"/>.
/// </summary>
/// <remarks>
/// Every method deletes at most <c>maxRows</c> rows in one statement and returns how many it deleted, so a caller bounds the work of
/// one cycle by calling until a call returns fewer rows than it asked for. Calls are safe from several instances at once: a row
/// another call is deleting is skipped, never waited for and never counted twice. Ages are measured on the store's own clock
/// (the <see cref="TimeProvider"/> it was created with). A row is deleted only when it is strictly older than the age given, so a row
/// exactly at the boundary is kept. A store that does not keep a kind of row returns 0 for it.
/// </remarks>
public interface IRetentionStore
{
    /// <summary>Deletes outbox rows the relay marked sent at least <paramref name="minAge"/> ago. Rows not yet sent are never deleted, claimed or not.</summary>
    /// <param name="minAge">How long ago the row was sent. Greater than zero.</param>
    /// <param name="maxRows">The most rows to delete. At least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct);

    /// <summary>
    /// Deletes inbox records created more than <paramref name="minAge"/> ago. A record inside that age is kept, so a message the broker
    /// delivers again within it is still recognised as a duplicate. After it is deleted, a redelivery of the same message is handled again.
    /// </summary>
    /// <param name="minAge">The dedupe window: how long a record must protect against a redelivery. Greater than zero.</param>
    /// <param name="maxRows">The most rows to delete. At least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct);

    /// <summary>Deletes quarantine records that were replayed or discarded at least <paramref name="minAge"/> ago. An active record is never deleted, whatever its age.</summary>
    /// <param name="minAge">How long ago the record was resolved. Greater than zero.</param>
    /// <param name="maxRows">The most rows to delete. At least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct);

    /// <summary>Deletes idempotency receipts whose retention has passed. Correctness does not depend on it: a claim already ignores an expired receipt.</summary>
    /// <param name="maxRows">The most rows to delete. At least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct);
}

/// <summary>What is waiting in the outbox, measured on the store's clock.</summary>
/// <param name="Pending">Committed rows not yet sent whose due time has passed, claimed by a relay or not. Rows scheduled for later are not counted: they are not late.</param>
/// <param name="OldestDueAt">The earliest due time among the pending rows, or <see langword="null"/> when there are none. The age of the backlog is the store's now minus this.</param>
public readonly record struct OutboxBacklog(long Pending, DateTimeOffset? OldestDueAt);

/// <summary>
/// Reports the outbox backlog. Implemented by the <see cref="IMessageStore"/> itself and tested with <c>is</c>. One cheap indexed query.
/// </summary>
public interface IOutboxBacklogStore
{
    /// <summary>Counts the pending rows and finds the oldest due time.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The backlog.</returns>
    ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct);
}
