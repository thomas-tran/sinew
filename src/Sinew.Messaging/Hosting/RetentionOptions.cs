using System;

namespace Sinew.Messaging;

/// <summary>
/// What the retention loop deletes and how fast. Passed to <see cref="SinewMessagingBuilder.UseRetention"/>. Nothing is deleted unless
/// <c>UseRetention</c> is called, and then only the kinds set here: a store keeps every outbox row, inbox record and quarantine record
/// until a setting below says otherwise. Every age is measured on the store's clock.
/// </summary>
/// <remarks>
/// Each cycle deletes in batches of <see cref="BatchSize"/> and stops after <see cref="MaxBatchesPerCycle"/> batches per kind, so one
/// cycle's work is bounded and a large backlog is worked off over several cycles. Several instances may run the loop at once: they take
/// different rows, never the same row twice. To give the work to fewer instances, turn <see cref="MessagingHostOptions.RunMaintenance"/>
/// off on the others: the loop runs with the maintenance services.
/// </remarks>
public sealed class RetentionOptions
{
    /// <summary>The shortest <see cref="Inbox"/> window accepted: one hour.</summary>
    public static TimeSpan MinimumInboxWindow => TimeSpan.FromHours(1);

    /// <summary>
    /// How long an outbox row is kept after the relay sent it. Rows not yet sent are never deleted. <see langword="null"/> keeps every
    /// row. Sent rows are only history: deleting them loses the record of what was sent and when, and lets the same message ID be staged
    /// again. Default <see langword="null"/>.
    /// </summary>
    public TimeSpan? SentOutbox { get; set; }

    /// <summary>
    /// The inbox dedupe window: how long after a message was first handled a redelivery of it is still recognised as a duplicate. An
    /// inbox record younger than this is never deleted. After it is deleted, a redelivery of the same message is handled again, so the
    /// window must be longer than the longest time a broker can redeliver a message or a relay can resend one (the message's time to live
    /// plus the longest relay outage you accept). At least <see cref="MinimumInboxWindow"/>. <see langword="null"/> keeps every record,
    /// which is the only setting under which a duplicate is never handled twice. Default <see langword="null"/>.
    /// </summary>
    public TimeSpan? Inbox { get; set; }

    /// <summary>
    /// How long a quarantine record is kept after an operator replayed or discarded it. An active record is never deleted. The record
    /// holds who resolved it, so deleting it deletes that audit trail. <see langword="null"/> keeps every record. Default <see langword="null"/>.
    /// </summary>
    public TimeSpan? ResolvedQuarantine { get; set; }

    /// <summary>
    /// Deletes idempotency receipts whose retention has passed. This changes no behaviour: a claim already ignores an expired receipt, so
    /// the setting only recovers space. Default <see langword="true"/>.
    /// </summary>
    public bool ExpiredReceipts { get; set; } = true;

    /// <summary>The time between cycles. Default five minutes.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The most rows one delete statement removes. A small batch keeps locks short. Default 500.</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>The most batches one cycle runs per kind of row, so a cycle never runs for ever. Default 20.</summary>
    public int MaxBatchesPerCycle { get; set; } = 20;

    internal void Validate()
    {
        RequirePositive(SentOutbox, nameof(SentOutbox));
        RequirePositive(ResolvedQuarantine, nameof(ResolvedQuarantine));
        RequirePositive(Inbox, nameof(Inbox));
        if (Inbox is { } window && window < MinimumInboxWindow)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Inbox),
                window,
                $"The inbox window is {window}, below the minimum of {MinimumInboxWindow}. A record younger than the broker's redelivery time protects against duplicates, and a lock timeout redelivers within minutes. Use a window of at least {MinimumInboxWindow}, in practice days (see the retention guide), or leave Inbox unset to keep every record.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Interval, TimeSpan.Zero, nameof(Interval));
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1, nameof(BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBatchesPerCycle, 1, nameof(MaxBatchesPerCycle));
    }

    private static void RequirePositive(TimeSpan? age, string name)
    {
        if (age is { } value && value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be greater than zero, or null to keep every row.");
        }
    }
}
