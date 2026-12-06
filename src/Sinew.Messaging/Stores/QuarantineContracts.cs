using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Where a quarantined message stands.</summary>
public enum QuarantineStatus
{
    /// <summary>Parked: waiting for an operator to replay or discard it.</summary>
    Active = 0,

    /// <summary>An operator replayed it and the consumer handled it.</summary>
    Replayed = 1,

    /// <summary>An operator gave it up. It will not be handled.</summary>
    Discarded = 2,
}

/// <summary>A message the consumer refused, as written to the quarantine. The payload is stored as received, so an encrypted payload stays encrypted.</summary>
public sealed record QuarantineEntry
{
    /// <summary>The ID operators use to replay or discard it. Unique across the store. Chosen by the writer.</summary>
    public required string QuarantineId { get; init; }

    /// <summary>The tenant, or <see langword="null"/>. Stored as the empty string.</summary>
    public string? Tenant { get; init; }

    /// <summary>The consumer that refused it; a replay runs through this consumer.</summary>
    public required string Consumer { get; init; }

    /// <summary>The message ID, or <see langword="null"/> when the envelope could not be read.</summary>
    public string? MessageId { get; init; }

    /// <summary>The reason code, for example <see cref="RejectReason.NoHandler"/>.</summary>
    public required string Reason { get; init; }

    /// <summary>Free text that says why. Never payload content.</summary>
    public string? Description { get; init; }

    /// <summary>How many times the broker delivered the message before it was quarantined.</summary>
    public int DeliveryCount { get; init; }

    /// <summary>The received headers and broker properties, in a form only Sinew reads. Stores keep it as opaque bytes.</summary>
    public required byte[] Envelope { get; init; }

    /// <summary>The payload bytes as received.</summary>
    public required byte[] Payload { get; init; }
}

/// <summary>A quarantined message and its state.</summary>
/// <param name="Entry">What was written.</param>
/// <param name="QuarantinedAt">When it was written, on the store's clock.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="ResolvedAt">When it was replayed or discarded, or <see langword="null"/> while it is active.</param>
public sealed record QuarantineRecord(QuarantineEntry Entry, DateTimeOffset QuarantinedAt, QuarantineStatus Status, DateTimeOffset? ResolvedAt);

/// <summary>Which quarantined messages to list.</summary>
public sealed record QuarantineQuery
{
    /// <summary>Only this consumer's, or <see langword="null"/> for all.</summary>
    public string? Consumer { get; init; }

    /// <summary>Only this reason code, or <see langword="null"/> for all.</summary>
    public string? Reason { get; init; }

    /// <summary>Only this status. Defaults to <see cref="QuarantineStatus.Active"/>; <see langword="null"/> lists every status.</summary>
    public QuarantineStatus? Status { get; init; } = QuarantineStatus.Active;

    /// <summary>The most records to return, oldest first. Default 100.</summary>
    public int MaxRecords { get; init; } = 100;
}

/// <summary>
/// The quarantine, implemented by the <see cref="IStoreTransaction"/> of stores that support it. A separate interface, tested with
/// <c>is</c>, so a store can add it without breaking its existing implementation, like <see cref="IReceiptTransaction"/>.
/// </summary>
/// <remarks>
/// Reads see committed records and this transaction's own writes. The store's own clock stamps <see cref="QuarantineRecord.QuarantinedAt"/>
/// and <see cref="QuarantineRecord.ResolvedAt"/>. Nothing here deletes a record: retention of resolved records is not built.
/// </remarks>
public interface IQuarantineTransaction
{
    /// <summary>
    /// Writes a record unless an active one already exists for the same tenant, consumer and message ID (a message redelivered after its
    /// quarantine was written but not its settlement is not quarantined twice). A record with no message ID is always written. A store may
    /// answer <see langword="false"/> at once for a duplicate another open transaction is adding, instead of waiting for it.
    /// </summary>
    /// <param name="entry">The message.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="true"/> when a record was added.</returns>
    ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct);

    /// <summary>Lists records, oldest first.</summary>
    /// <param name="query">What to list.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The records.</returns>
    ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct);

    /// <summary>Reads one record.</summary>
    /// <param name="quarantineId">The ID.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The record, or <see langword="null"/>.</returns>
    ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct);

    /// <summary>Moves an active record to <see cref="QuarantineStatus.Replayed"/> or <see cref="QuarantineStatus.Discarded"/>. A record that is not active is left as it is.</summary>
    /// <param name="quarantineId">The ID.</param>
    /// <param name="status">The new status. Not <see cref="QuarantineStatus.Active"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="true"/> when this call resolved the record; <see langword="false"/> when it does not exist or was already resolved.</returns>
    /// <exception cref="ArgumentException"><paramref name="status"/> is <see cref="QuarantineStatus.Active"/>.</exception>
    ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, CancellationToken ct);
}
