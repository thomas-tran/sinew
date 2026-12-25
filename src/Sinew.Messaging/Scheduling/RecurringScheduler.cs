using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>What to do with occurrences that came due while no scheduler was running (a deployment, an outage).</summary>
public enum Missed
{
    /// <summary>Stage one catch-up occurrence, for the latest missed due time, however many were missed. The default.</summary>
    RunOnce,

    /// <summary>Stage nothing for missed due times and wait for the next one.</summary>
    Skip,
}

/// <summary>Settings for <see cref="RecurringScheduler"/>.</summary>
public sealed class RecurringOptions
{
    /// <summary>The wait between ticks in <see cref="RecurringScheduler.RunAsync"/>. Default one second. Longer than zero.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How late a tick may be before an occurrence counts as missed and <see cref="Missed"/> applies. Default one minute, so a tick that is
    /// a few seconds behind never skips a run. Not negative.
    /// </summary>
    public TimeSpan MissedThreshold { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most due schedules handled per tick. Default 100. At least 1.</summary>
    public int MaxSchedulesPerTick { get; set; } = 100;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TickInterval, TimeSpan.Zero, nameof(TickInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(MissedThreshold, TimeSpan.Zero, nameof(MissedThreshold));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSchedulesPerTick, 1, nameof(MaxSchedulesPerTick));
    }
}

/// <summary>One registered recurring message: what to send, and when.</summary>
internal sealed record RecurringDefinition(
    string Name,
    RecurringSchedule Schedule,
    Missed Missed,
    Action<MessageSerializer> RequireStageable,
    Func<MessageStager, IStoreTransaction, StageOptions, CancellationToken, ValueTask<string>> Stage);

/// <summary>
/// Stages recurring messages. The schedules are stored in the message store, so they survive a restart; every instance may run a
/// scheduler, because an occurrence is staged in the same transaction that advances the schedule, guarded by a version compare-and-set,
/// so it is staged once. The consumer host runs it when <see cref="MessagingHostOptions.RunRecurring"/> is set; otherwise start
/// <see cref="RunAsync"/> from a hosted service of your own.
/// </summary>
/// <remarks>
/// Every time decision uses the <see cref="TimeProvider"/>, so a test advances a fake clock and calls <see cref="TickAsync"/>. Not built: an
/// overlap policy, pause and resume, time zones, and marking a removed schedule as orphaned (a schedule no longer in code stays stored
/// and is simply not fired).
/// </remarks>
public sealed class RecurringScheduler
{
    // A schedule with no further occurrence is parked here instead of being deleted, so its history stays.
    private static readonly DateTimeOffset Never = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Guards the catch-up search: an interval of one second after a very long outage would otherwise loop for millions of steps.
    private const int MaxCatchUpSteps = 100_000;

    private readonly IMessageStore _store;
    private readonly MessageStager _stager;
    private readonly MessageSerializer _serializer;
    private readonly TimeProvider _time;
    private readonly RecurringOptions _options;
    private readonly Dictionary<string, RecurringDefinition> _definitions;
    private readonly string[] _names;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly BackoffPolicy _backoff = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), () => 1.0);

    // Schedules whose last occurrence failed to stage, with when each may be tried again. Kept in memory: after a restart every schedule is
    // tried at once. Guards the dictionary only; a tick may run on several threads.
    private readonly Dictionary<string, (int Failures, DateTimeOffset RetryAt)> _failing = new(StringComparer.Ordinal);
    private readonly Lock _failingGate = new();
    private volatile bool _storeLacksRecurring;

    internal RecurringScheduler(
        IMessageStore store,
        MessageStager stager,
        MessageSerializer serializer,
        TimeProvider time,
        RecurringOptions options,
        IReadOnlyList<RecurringDefinition> definitions,
        IMeterFactory? meterFactory,
        ILogger<RecurringScheduler>? logger)
    {
        _store = store;
        _stager = stager;
        _serializer = serializer;
        _time = time;
        _options = options;
        _definitions = new Dictionary<string, RecurringDefinition>(StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            _definitions.Add(definition.Name, definition);
        }

        _names = [.. _definitions.Keys];
        _telemetry = new MessagingTelemetry(meterFactory);
        _logger = logger;
    }

    /// <summary>
    /// The message ID of an occurrence: the text of a version 7 GUID whose timestamp is the due time and whose remaining bits come from a hash of the
    /// schedule name. Deterministic, so a duplicate staging of one occurrence has one ID and the outbox and consumers drop the copy.
    /// </summary>
    /// <param name="name">The schedule name.</param>
    /// <param name="due">The due time of the occurrence.</param>
    /// <returns>The message ID.</returns>
    public static string OccurrenceId(string name, DateTimeOffset due)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(name), hash);

        Span<byte> bytes = stackalloc byte[16];
        var millis = due.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(millis >> (8 * (5 - i)));
        }

        bytes[6] = (byte)(0x70 | (hash[0] & 0x0F));
        bytes[7] = hash[1];
        bytes[8] = (byte)(0x80 | (hash[2] & 0x3F));
        hash[3..10].CopyTo(bytes[9..]);
        return new Guid(bytes, bigEndian: true).ToString("D", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Writes the definitions to the store: new schedules are created, a schedule whose expression changed gets a new next due time, an
    /// unchanged one keeps its state. Run it once at start. It fails fast: a message that has no registered contract or a schedule that
    /// can never fire is refused here, not at the first due time.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">A definition is unusable, or the store has no recurring support.</exception>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        await WriteDefinitionsAsync(PlanDefinitions(), ct).ConfigureAwait(false);
    }

    internal void RequireUsableDefinitions() => _ = PlanDefinitions();

    // Checks every definition before anything is written, so a mistake of the service is found without touching the store.
    private List<(RecurringDefinition Definition, DateTimeOffset FirstDue)> PlanDefinitions()
    {
        var now = _time.GetUtcNow();
        var plan = new List<(RecurringDefinition, DateTimeOffset)>(_definitions.Count);
        foreach (var definition in _definitions.Values)
        {
            Validate(definition, now, out var firstDue);
            plan.Add((definition, firstDue));
        }

        return plan;
    }

    private async Task WriteDefinitionsAsync(List<(RecurringDefinition Definition, DateTimeOffset FirstDue)> plan, CancellationToken ct)
    {
        foreach (var (definition, firstDue) in plan)
        {
            var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await Recurring(transaction).SyncRecurringAsync(definition.Name, definition.Schedule.Text, firstDue, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stages every occurrence of this service's schedules that is due now. Safe to call from many instances at once. Stored schedules the
    /// service no longer defines are not read. A schedule whose occurrence fails to stage is logged and counted, stays due, and is retried
    /// at the next tick; the others still run. A schedule that fails again is held back for a growing time, up to 30 seconds, so it neither
    /// fills the tick nor logs on every tick.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many occurrences this call staged.</returns>
    public async Task<int> TickAsync(CancellationToken ct = default)
    {
        var names = NamesNotHeldBack();
        if (names.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<RecurringRecord> due;
        var read = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (read.ConfigureAwait(false))
        {
            due = await Recurring(read).ListDueRecurringAsync(names, _options.MaxSchedulesPerTick, ct).ConfigureAwait(false);
        }

        var staged = 0;
        foreach (var row in due)
        {
            if (_definitions.TryGetValue(row.Name, out var definition) && await TryFireAsync(definition, row, ct).ConfigureAwait(false))
            {
                staged++;
            }
        }

        return staged;
    }

    /// <summary>
    /// Syncs, then ticks every <see cref="RecurringOptions.TickInterval"/> until cancelled. A failed tick is logged and retried at the next one.
    /// An unusable definition ends the call at once; a store that is down at start is retried with a growing delay, up to 30 seconds, so a
    /// slow database does not stop the host.
    /// </summary>
    /// <param name="ct">Stops the loop.</param>
    /// <returns>A task that completes when the token is cancelled.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await SyncWithRetryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The loop must outlive a store outage; the failure is logged and the occurrence stays due.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (_logger is not null)
                {
                    RecurringLog.TickFailed(_logger, ex);
                }
            }

            try
            {
                await Task.Delay(_options.TickInterval, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SyncWithRetryAsync(CancellationToken ct)
    {
        for (var failures = 1; ; failures++)
        {
            // Planned again on each attempt so a schedule created after a long outage starts from the time the store came back, and
            // outside the try so that an unusable definition ends the call instead of being retried.
            var plan = PlanDefinitions();
            try
            {
                await WriteDefinitionsAsync(plan, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !_storeLacksRecurring)
            {
                if (_logger is not null)
                {
                    RecurringLog.SyncFailed(_logger, ex);
                }
            }

            await Task.Delay(_backoff.DelayAfter(failures), _time, ct).ConfigureAwait(false);
        }
    }

    private void Validate(RecurringDefinition definition, DateTimeOffset now, out DateTimeOffset firstDue)
    {
        try
        {
            definition.RequireStageable(_serializer);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Recurring schedule '{definition.Name}' cannot be staged: {ex.Message}", ex);
        }

        firstDue = definition.Schedule.NextAfter(now)
            ?? throw new InvalidOperationException($"Recurring schedule '{definition.Name}' ({definition.Schedule.Text}) never comes due: no date matches it. Check the day and month fields.");
    }

    private async Task<bool> TryFireAsync(RecurringDefinition definition, RecurringRecord row, CancellationToken ct)
    {
        try
        {
            var fired = await FireAsync(definition, row, ct).ConfigureAwait(false);
            ClearFailure(row.Name);
            return fired;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // One schedule's failure must not stop the others; it is logged, counted and retried at the next tick.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _telemetry.RecurringRun(row.Name, "failed");
            RecordFailure(row.Name);
            if (_logger is not null)
            {
                RecurringLog.FireFailed(_logger, ex, row.Name);
            }

            return false;
        }
    }

    private List<string> NamesNotHeldBack()
    {
        var now = _time.GetUtcNow();
        lock (_failingGate)
        {
            return _names.Where(name => !_failing.TryGetValue(name, out var failing) || failing.RetryAt <= now).ToList();
        }
    }

    // The first failure is retried at the next tick; a repeated one waits, so a schedule that can never stage does not use up a tick's
    // slots, starving the schedules behind it, or log an error every tick.
    private void RecordFailure(string name)
    {
        var now = _time.GetUtcNow();
        lock (_failingGate)
        {
            var failures = _failing.TryGetValue(name, out var failing) ? failing.Failures + 1 : 1;
            _failing[name] = (failures, failures < 2 ? now : now + _backoff.DelayAfter(failures - 1));
        }
    }

    private void ClearFailure(string name)
    {
        lock (_failingGate)
        {
            _failing.Remove(name);
        }
    }

    private async Task<bool> FireAsync(RecurringDefinition definition, RecurringRecord row, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var fireDue = LatestDueAtOrBefore(definition.Schedule, row.NextDue, now);
        var nextDue = definition.Schedule.NextAfter(now) ?? Never;
        var late = now - row.NextDue > _options.MissedThreshold;
        var skip = late && definition.Missed == Missed.Skip;

        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            if (!await Recurring(transaction).AdvanceRecurringAsync(row.Name, row.Version, nextDue, fireDue, ct).ConfigureAwait(false))
            {
                // Another instance advanced it first. Nothing was staged, and the transaction ends without committing.
                return false;
            }

            if (!skip)
            {
                await definition.Stage(_stager, transaction, new StageOptions { MessageId = OccurrenceId(row.Name, fireDue) }, ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        _telemetry.RecurringRun(row.Name, skip ? "skipped" : late ? "missed" : "run");
        return !skip;
    }

    // The latest due time that is not after now, walking forward from the stored next due time.
    private static DateTimeOffset LatestDueAtOrBefore(RecurringSchedule schedule, DateTimeOffset nextDue, DateTimeOffset now)
    {
        var latest = nextDue;
        for (var steps = 0; steps < MaxCatchUpSteps; steps++)
        {
            if (schedule.NextAfter(latest) is { } following && following <= now)
            {
                latest = following;
                continue;
            }

            break;
        }

        return latest;
    }

    private IRecurringTransaction Recurring(IStoreTransaction transaction)
    {
        if (transaction is IRecurringTransaction recurring)
        {
            return recurring;
        }

        // A store outage can also surface as an InvalidOperationException, so the start-up retry cannot tell the two apart by type.
        _storeLacksRecurring = true;
        throw new InvalidOperationException($"The message store ({_store.GetType().Name}) does not support recurring schedules: its transactions do not implement IRecurringTransaction.");
    }
}
