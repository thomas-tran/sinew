using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>What <see cref="IOutboxQuarantineStore.ReleaseQuarantinedOutboxAsync"/> did.</summary>
public enum OutboxReleaseOutcome
{
    /// <summary>The message is in the outbox again and the record is <see cref="QuarantineStatus.Replayed"/>.</summary>
    Released,

    /// <summary>The record does not exist or was already resolved. Nothing was written.</summary>
    NotActive,

    /// <summary>The outbox already holds a message with this ID for the tenant, sent or not. Nothing was written, and the record stays active.</summary>
    MessageIdInUse,
}

/// <summary>
/// Moves an outbox row into the quarantine and back. Optional: a store implements it next to <see cref="IMessageStore"/>, and the relay
/// tests for it with <c>is</c>, like <see cref="IRetentionStore"/>. <see cref="UnreadableRowPolicy.Quarantine"/> needs it. The
/// store's transactions must implement <see cref="IQuarantineTransaction"/>, through which operators read and discard the records.
/// </summary>
/// <remarks>
/// Each call is one transaction: the message is in the outbox or an active record of the quarantine, never in both and never in neither.
/// The store does not judge whether the row is readable; the caller decides which rows to move.
/// </remarks>
public interface IOutboxQuarantineStore
{
    /// <summary>
    /// Deletes a claimed row from the outbox and writes <paramref name="entry"/> to the quarantine. The row is matched as
    /// <see cref="IMessageStore.MarkSentAsync(System.Collections.Generic.IReadOnlyList{ClaimedOutboxMessage}, long, CancellationToken)"/>
    /// matches it: by its sequence, still unsent and still holding <paramref name="fence"/>.
    /// </summary>
    /// <remarks>
    /// When an active record for the same tenant, consumer and message ID exists, the entry is still written, with
    /// <see cref="QuarantineEntry.MessageId"/> <see langword="null"/>: the row leaves the outbox, so its bytes must be kept.
    /// </remarks>
    /// <param name="row">The row, as <see cref="IMessageStore.ClaimOutboxAsync"/> returned it.</param>
    /// <param name="fence">The fence the row was claimed under.</param>
    /// <param name="entry">What to record. It must hold everything needed to put the row back.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="true"/> when the row was moved; <see langword="false"/> when the claim is no longer held, and then nothing was written.</returns>
    ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct);

    /// <summary>
    /// Writes <paramref name="message"/> to the outbox and resolves the active record as <see cref="QuarantineStatus.Replayed"/>. The row
    /// gets a new sequence, so it is sent after the rows already committed.
    /// </summary>
    /// <param name="quarantineId">The record.</param>
    /// <param name="message">The row to write.</param>
    /// <param name="releasedBy">Who releases it. Not empty.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What happened. Only <see cref="OutboxReleaseOutcome.Released"/> wrote anything.</returns>
    ValueTask<OutboxReleaseOutcome> ReleaseQuarantinedOutboxAsync(string quarantineId, OutboxMessage message, string releasedBy, CancellationToken ct);
}
