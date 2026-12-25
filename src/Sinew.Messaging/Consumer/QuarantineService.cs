using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>What <see cref="QuarantineService.ReplayAsync"/> did with a quarantined message.</summary>
public enum ReplayOutcome
{
    /// <summary>The consumer handled the message. The record is now <see cref="QuarantineStatus.Replayed"/>.</summary>
    Handled,

    /// <summary>The consumer still refuses or fails the message. The record stays active.</summary>
    StillFailing,

    /// <summary>No record has that ID.</summary>
    NotFound,

    /// <summary>The record was already replayed or discarded.</summary>
    NotActive,

    /// <summary>This service has no subscription with the record's consumer name, so nothing here can handle it. The record stays active.</summary>
    UnknownConsumer,

    /// <summary>The stored envelope could not be read back (written by a newer version, or damaged). The record stays active; discard it or replay it with a newer version.</summary>
    Unreadable,

    /// <summary>The record is an outbox row the relay parked, and the row is in the outbox again with its original message ID. The relay sends it. The record is now <see cref="QuarantineStatus.Replayed"/>.</summary>
    Released,

    /// <summary>The record is an outbox row the relay parked, and the outbox already holds a message with its ID. The record stays active; discard it if that message replaces it.</summary>
    AlreadyInOutbox,
}

/// <summary>
/// Lists, replays and discards the messages consumers parked in the quarantine (<see cref="MessageConsumerOptions.QuarantineRejected"/>).
/// A replay runs the stored message through the same consumer that rejected it, with the same wire profile, allowlist, dedupe and
/// handler, so a message that was refused for a bug the service has since fixed is handled the normal way. The damaged outbox rows the
/// relay parked (<see cref="UnreadableRowPolicy.Quarantine"/>) are here too: a replay puts one back in the outbox.
/// </summary>
/// <remarks>
/// A replay resolves the record in the transaction that runs the handler, so the record says <see cref="QuarantineStatus.Replayed"/>
/// exactly when the handler's work committed. A discard or another replay that resolves the record first makes this replay return
/// <see cref="ReplayOutcome.NotActive"/> without handling it; on a database store, one that comes while this replay runs waits for it and
/// then finds the record resolved. A consumer without a message store has no transaction to resolve the record in: it is resolved after
/// the handler ran, and a discard in between is logged. The consumer's <see cref="MessageConsumerOptions.OnSucceeded"/> and <see cref="MessageConsumerOptions.OnFailed"/> hooks run
/// on a replay as on a delivery. A replay or discard names an actor, which the store records with the time and the outcome on the quarantine
/// record and which is written to the log. Sinew does not authenticate the actor: it is whatever the caller passes, so the caller (an admin
/// endpoint behind authorization, say) must pass the identity it has verified.
/// <para>
/// This is an operator API. It checks no caller and applies no tenant scope: protect the endpoint or tool that reaches it.
/// <see cref="QuarantineQuery.Tenant"/> narrows a listing but is not an access check, and <see cref="GetAsync"/>, <see cref="ReplayAsync"/>
/// and <see cref="DiscardAsync"/> act on any ID.
/// </para>
/// </remarks>
public sealed class QuarantineService
{
    private readonly IMessageStore _store;
    private readonly Func<string, MessageConsumer?> _consumers;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly int _outboxShards;

    internal QuarantineService(IMessageStore store, Func<string, MessageConsumer?> consumers, MessagingTelemetry telemetry, ILogger<QuarantineService>? logger = null, int outboxShards = 1)
    {
        _store = store;
        _consumers = consumers;
        _telemetry = telemetry;
        _logger = logger;
        _outboxShards = outboxShards;
    }

    /// <summary>Lists quarantined messages, oldest first.</summary>
    /// <param name="query">What to list, or <see langword="null"/> for the first 100 active records of every consumer.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The records. Payloads are returned as stored, so an encrypted payload is still encrypted, unless the query leaves them out (<see cref="QuarantineQuery.IncludeEnvelopeAndPayload"/>).</returns>
    /// <exception cref="InvalidOperationException">The store does not support quarantine.</exception>
    public async ValueTask<IReadOnlyList<QuarantineRecord>> ListAsync(QuarantineQuery? query = null, CancellationToken ct = default)
    {
        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        return await Quarantine(transaction).ListQuarantineAsync(query ?? new QuarantineQuery(), ct).ConfigureAwait(false);
    }

    /// <summary>Reads one record.</summary>
    /// <param name="quarantineId">The ID from <see cref="QuarantineEntry.QuarantineId"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The record, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidOperationException">The store does not support quarantine.</exception>
    public async ValueTask<QuarantineRecord?> GetAsync(string quarantineId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        return await Quarantine(transaction).GetQuarantineAsync(quarantineId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a quarantined message through its consumer again, or puts an outbox row the relay parked
    /// (<see cref="RejectReason.UnreadableOutboxRow"/>) back in the outbox with its original message ID, for the relay to send.
    /// </summary>
    /// <param name="quarantineId">The ID.</param>
    /// <param name="actor">Who replays it. Recorded on the record when the replay succeeds, and written to the log. Use a stable identifier (a user ID or a service name), not free text, and not personal data you would not keep: Sinew does not check or hide it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What happened. Only <see cref="ReplayOutcome.Handled"/> and <see cref="ReplayOutcome.Released"/> resolve the record.</returns>
    /// <exception cref="ArgumentException"><paramref name="actor"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store does not support quarantine, or the record is an outbox row and the store does not implement <see cref="IOutboxQuarantineStore"/>.</exception>
    public async ValueTask<ReplayOutcome> ReplayAsync(string quarantineId, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var record = await GetAsync(quarantineId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return Refused(quarantineId, actor, ReplayOutcome.NotFound);
        }

        if (record.Status != QuarantineStatus.Active)
        {
            return Refused(quarantineId, actor, ReplayOutcome.NotActive);
        }

        var entry = record.Entry;
        if (ParkedOutboxRow.Is(entry))
        {
            return await ReleaseAsync(entry, actor, ct).ConfigureAwait(false);
        }

        if (_consumers(entry.Consumer) is not { } consumer)
        {
            return Refused(quarantineId, actor, ReplayOutcome.UnknownConsumer);
        }

        // Delivery count restarts at 1: the count belongs to the broker's attempts, and a policy that reads it would otherwise reject at once.
        if (!QuarantineEnvelope.TryRead(entry.Envelope, entry.Payload, 1, DetachedMessage.Instance, out var envelope))
        {
            if (_logger is not null)
            {
                QuarantineLog.Unreadable(_logger, quarantineId, entry.Consumer, actor);
            }

            return ReplayOutcome.Unreadable;
        }

        var claim = new ReplayClaim(quarantineId, actor);
        SettlementDecision decision;
        try
        {
            decision = await consumer.ReplayAsync(envelope, claim, ct).ConfigureAwait(false);
        }
        catch (ReplayClaimLostException)
        {
            return Refused(quarantineId, actor, ReplayOutcome.NotActive);
        }

        if (claim.IsCommitted)
        {
            _telemetry.QuarantineResolved("replayed");
        }
        else if (decision.Kind != SettlementKind.Complete)
        {
            if (_logger is not null)
            {
                QuarantineLog.StillFailing(_logger, quarantineId, entry.Consumer, actor, decision.Reason ?? decision.Kind.ToString());
            }

            return ReplayOutcome.StillFailing;
        }
        else if (!await ResolveAsync(quarantineId, QuarantineStatus.Replayed, actor, null, ct).ConfigureAwait(false) && _logger is not null)
        {
            QuarantineLog.ResolvedDuringReplay(_logger, quarantineId, entry.Consumer, actor);
        }

        if (_logger is not null)
        {
            QuarantineLog.Replayed(_logger, quarantineId, entry.Consumer, actor);
        }

        return ReplayOutcome.Handled;
    }

    // The ID is what the operator typed, which may match no record, so it is shown escaped.
    private ReplayOutcome Refused(string quarantineId, string actor, ReplayOutcome outcome)
    {
        if (_logger is not null)
        {
            QuarantineLog.ReplayRefused(_logger, WireText.Show(quarantineId), actor, outcome);
        }

        return outcome;
    }

    private async ValueTask<ReplayOutcome> ReleaseAsync(QuarantineEntry entry, string actor, CancellationToken ct)
    {
        if (_store is not IOutboxQuarantineStore store)
        {
            throw new InvalidOperationException(
                $"The record is an outbox row, and {_store.GetType().Name} cannot put it back in the outbox (it does not implement IOutboxQuarantineStore).");
        }

        // A row that is still damaged would be parked again, or block the shard of a relay that does not park.
        if (!ParkedOutboxRow.TryRead(entry, out var row)
            || !EnvelopeFormat.TryRead(row.Envelope.Span, out var header, out _)
            || header.Id != row.MessageId
            || (header.Tenant ?? string.Empty) != (row.Tenant ?? string.Empty))
        {
            if (_logger is not null)
            {
                QuarantineLog.Unreadable(_logger, entry.QuarantineId, entry.Consumer, actor);
            }

            return ReplayOutcome.Unreadable;
        }

        // No relay claims a shard past the shard count, which may have been lowered since the row was staged.
        if (row.Shard >= _outboxShards)
        {
            row = row with { Shard = MessageStager.ShardOf(row.Tenant, row.OrderingKey ?? row.MessageId, _outboxShards) };
        }

        switch (await store.ReleaseQuarantinedOutboxAsync(entry.QuarantineId, row, actor, ct).ConfigureAwait(false))
        {
            case OutboxReleaseOutcome.NotActive:
                return Refused(entry.QuarantineId, actor, ReplayOutcome.NotActive);
            case OutboxReleaseOutcome.MessageIdInUse:
                return Refused(entry.QuarantineId, actor, ReplayOutcome.AlreadyInOutbox);
            default:
                _telemetry.QuarantineResolved("released");
                if (_logger is not null)
                {
                    QuarantineLog.Released(_logger, entry.QuarantineId, actor);
                }

                return ReplayOutcome.Released;
        }
    }

    /// <summary>Gives a quarantined message up: it will not be handled. The record is kept, as <see cref="QuarantineStatus.Discarded"/>.</summary>
    /// <param name="quarantineId">The ID.</param>
    /// <param name="actor">Who discards it. Recorded on the record and written to the log; see <see cref="ReplayAsync"/> for what to put here.</param>
    /// <param name="note">Why, or <see langword="null"/>. Recorded on the record, not logged.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="true"/> when this call discarded it; <see langword="false"/> when it does not exist or was already resolved.</returns>
    /// <exception cref="ArgumentException"><paramref name="actor"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The store does not support quarantine.</exception>
    public async ValueTask<bool> DiscardAsync(string quarantineId, string actor, string? note = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var resolved = await ResolveAsync(quarantineId, QuarantineStatus.Discarded, actor, note, ct).ConfigureAwait(false);
        if (_logger is null)
        {
            return resolved;
        }

        if (resolved)
        {
            QuarantineLog.Discarded(_logger, quarantineId, actor);
        }
        else
        {
            QuarantineLog.DiscardRefused(_logger, WireText.Show(quarantineId), actor);
        }

        return resolved;
    }

    private async ValueTask<bool> ResolveAsync(string quarantineId, QuarantineStatus status, string actor, string? note, CancellationToken ct)
    {
        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        var resolved = await Quarantine(transaction).ResolveQuarantineAsync(quarantineId, status, actor, note, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (resolved)
        {
            _telemetry.QuarantineResolved(status == QuarantineStatus.Replayed ? "replayed" : "discarded");
        }

        return resolved;
    }

    internal static IQuarantineTransaction Quarantine(IStoreTransaction transaction) =>
        transaction as IQuarantineTransaction
        ?? throw new InvalidOperationException(
            "The message store does not support quarantine (its transactions do not implement IQuarantineTransaction). Use a store that does: the in-memory, PostgreSQL and EF Core stores do.");

    // A replay is not a broker delivery: there is no lock to renew and nothing to settle. The consumer returns its decision to the caller.
    private sealed class DetachedMessage : IReceivedMessage
    {
        public static DetachedMessage Instance { get; } = new();

        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}

internal static partial class QuarantineLog
{
    [LoggerMessage(EventId = 210, Level = LogLevel.Information, Message = "Quarantined message {QuarantineId} was handled by consumer {Consumer} on replay by {Actor}.")]
    public static partial void Replayed(ILogger logger, string quarantineId, string consumer, string actor);

    [LoggerMessage(EventId = 211, Level = LogLevel.Warning, Message = "Replay of quarantined message {QuarantineId} by consumer {Consumer}, started by {Actor}, did not succeed ({Reason}). It stays quarantined.")]
    public static partial void StillFailing(ILogger logger, string quarantineId, string consumer, string actor, string reason);

    [LoggerMessage(EventId = 212, Level = LogLevel.Information, Message = "Quarantined message {QuarantineId} was discarded by {Actor}.")]
    public static partial void Discarded(ILogger logger, string quarantineId, string actor);

    [LoggerMessage(EventId = 213, Level = LogLevel.Warning, Message = "Quarantined message {QuarantineId} of consumer {Consumer} has a stored envelope this version cannot read, so the replay by {Actor} did nothing. It stays quarantined.")]
    public static partial void Unreadable(ILogger logger, string quarantineId, string consumer, string actor);

    [LoggerMessage(EventId = 214, Level = LogLevel.Warning, Message = "Quarantined message {QuarantineId} was handled by consumer {Consumer}, which has no message store, on replay by {Actor}, and the record was resolved by someone else meanwhile.")]
    public static partial void ResolvedDuringReplay(ILogger logger, string quarantineId, string consumer, string actor);

    [LoggerMessage(EventId = 215, Level = LogLevel.Information, Message = "Quarantined outbox row {QuarantineId} was put back in the outbox by {Actor}.")]
    public static partial void Released(ILogger logger, string quarantineId, string actor);

    [LoggerMessage(EventId = 216, Level = LogLevel.Warning, Message = "Replay of quarantined message {QuarantineId} by {Actor} did nothing ({Outcome}).")]
    public static partial void ReplayRefused(ILogger logger, string quarantineId, string actor, ReplayOutcome outcome);

    [LoggerMessage(EventId = 217, Level = LogLevel.Warning, Message = "Discard of quarantined message {QuarantineId} by {Actor} did nothing: there is no active record with that ID.")]
    public static partial void DiscardRefused(ILogger logger, string quarantineId, string actor);
}

/// <summary>A replay found its quarantine record already resolved when it tried to claim it. Nothing was handled.</summary>
internal sealed class ReplayClaimLostException : Exception
{
    public ReplayClaimLostException()
        : base("The quarantine record is no longer active.")
    {
    }
}

/// <summary>A replay's hold on its record, taken in the consumer's transaction before the dedupe check and the handler.</summary>
internal sealed class ReplayClaim(string quarantineId, string actor)
{
    /// <summary>The transaction that holds the claim committed: the record is <see cref="QuarantineStatus.Replayed"/>.</summary>
    public bool IsCommitted { get; private set; }

    /// <exception cref="ReplayClaimLostException">The record is not active, or another open transaction is resolving it.</exception>
    public async ValueTask TakeAsync(IStoreTransaction transaction, CancellationToken ct)
    {
        if (!await QuarantineService.Quarantine(transaction).ResolveQuarantineAsync(quarantineId, QuarantineStatus.Replayed, actor, null, ct).ConfigureAwait(false))
        {
            throw new ReplayClaimLostException();
        }
    }

    public void Committed() => IsCommitted = true;
}
