using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>What <see cref="OutboxRelay"/> does with a claimed outbox row whose stored envelope is damaged.</summary>
public enum UnreadableRowPolicy
{
    /// <summary>
    /// The row blocks its shard until an operator repairs or removes it. Other shards continue. No message is sent ahead of the row, so
    /// per-key order holds.
    /// </summary>
    Block = 0,

    /// <summary>
    /// The row is moved to the quarantine and the rest of the shard continues. This breaks per-key order for the row's ordering key: the
    /// later messages of the key are sent without it, and it is sent after them if an operator releases it. Needs a store that implements
    /// <see cref="IOutboxQuarantineStore"/>.
    /// </summary>
    Quarantine = 1,
}

/// <summary>Settings for <see cref="OutboxRelay"/>.</summary>
public sealed class RelayOptions
{
    /// <summary>A name unique to this relay process. Defaults to a random value.</summary>
    public string Instance { get; set; } = "relay-" + Guid.NewGuid().ToString("N");

    /// <summary>The number of outbox shards. Must match <see cref="MessageStager.Shards"/>.</summary>
    public int Shards { get; set; } = 1;

    /// <summary>How each route envelope is written to the transport. Defaults to CloudEvents everywhere. Must be the same set the stager uses.</summary>
    public WireProfiles? WireProfiles { get; set; }

    /// <summary>The most rows sent per shard and cycle. At least 1.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How long a shard lease and the row claims under it hold. The relay renews the lease before each destination's batch, and gives a
    /// send at most half of this time: a send that takes longer is abandoned, its rows are released and the shard backs off, so the
    /// relay marks or releases rows while it still holds the lease. Raise it if a broker can take longer than that to accept a batch. Longer than zero.
    /// </summary>
    public TimeSpan LeaseTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay after the first failed send of a shard. Longer than zero.</summary>
    public TimeSpan BackoffInitial { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest delay between attempts of a failing shard. Not below <see cref="BackoffInitial"/>.</summary>
    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Returns a value from 0 to 1 that spreads backoff delays. Defaults to a random value; tests set a constant.</summary>
    public Func<double>? Jitter { get; set; }

    /// <summary>The wait between cycles after a cycle that found work. Longer than zero.</summary>
    public TimeSpan ActivePollInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The wait between cycles after a cycle that found nothing. Longer than zero.</summary>
    public TimeSpan IdlePollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What to do with a row whose stored envelope is damaged. Default <see cref="UnreadableRowPolicy.Block"/>.
    /// <see cref="UnreadableRowPolicy.Quarantine"/> gives up per-key order for the ordering key of such a row, which is why it is opt-in.
    /// Only a row no build can read is moved. A row in a format this build does not know (a newer build wrote it), a wire profile that
    /// fails and a store failure block the shard under either value.
    /// </summary>
    public UnreadableRowPolicy UnreadableRows { get; set; } = UnreadableRowPolicy.Block;

    /// <summary>The destinations whose senders are created as ordered (<see cref="SinewMessagingBuilder.KeepOrder"/>).</summary>
    internal IReadOnlySet<string> OrderedDestinations { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    internal ClaimCheck? ClaimCheck { get; set; }

    internal void Validate()
    {
        if (!Enum.IsDefined(UnreadableRows))
        {
            throw new ArgumentOutOfRangeException(nameof(UnreadableRows), UnreadableRows, "Unknown policy.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1, nameof(BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseTtl, TimeSpan.Zero, nameof(LeaseTtl));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BackoffInitial, TimeSpan.Zero, nameof(BackoffInitial));
        ArgumentOutOfRangeException.ThrowIfLessThan(BackoffMax, BackoffInitial, nameof(BackoffMax));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ActivePollInterval, TimeSpan.Zero, nameof(ActivePollInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(IdlePollInterval, TimeSpan.Zero, nameof(IdlePollInterval));
    }
}

/// <summary>A snapshot of what a relay is doing, for health checks.</summary>
/// <param name="Now">The time of the snapshot.</param>
/// <param name="LastCycleCompletedAt">When the last cycle finished, or <see langword="null"/> before the first.</param>
/// <param name="ConsecutiveCycleFailures">Cycles in a row that failed on the store, counted by the run loop.</param>
/// <param name="LastCycleFailure">The exception type of the last failed cycle, or <see langword="null"/>.</param>
/// <param name="Shards">The shard count.</param>
/// <param name="LeasesHeld">Shards this relay holds the lease of.</param>
/// <param name="ShardsBackingOff">Shards skipped until a backoff passes after a failed send.</param>
/// <param name="ShardsFailing">Shards whose last attempt found a row it could not prepare for sending (an unreadable envelope, say). Such a shard stays blocked until the row is removed or the relay is upgraded.</param>
/// <param name="LeaseTtl">The lease lifetime.</param>
internal readonly record struct RelayStatus(
    DateTimeOffset Now,
    DateTimeOffset? LastCycleCompletedAt,
    int ConsecutiveCycleFailures,
    string? LastCycleFailure,
    int Shards,
    int LeasesHeld,
    int ShardsBackingOff,
    int ShardsFailing,
    TimeSpan LeaseTtl)
{
    /// <summary>The last comparison of the host clock with the database clock, or <see langword="null"/> when none was made.</summary>
    public ClockSkewSample? ClockSkew { get; init; }
}

/// <summary>What one relay cycle did.</summary>
/// <param name="Sent">Rows the broker accepted and the store marked sent.</param>
/// <param name="Released">Rows given back for a later attempt after a send failure.</param>
/// <param name="LeasesLost">Shards whose lease was lost before the sent rows could be marked.</param>
public readonly record struct RelayCycleResult(int Sent, int Released, int LeasesLost)
{
    /// <summary>Damaged rows moved to the quarantine. Always 0 under <see cref="UnreadableRowPolicy.Block"/>.</summary>
    public int Parked { get; init; }
}

/// <summary>
/// Sends committed outbox rows to the transport at least once. Each shard is sent by one lease holder at a time; the lease's
/// fencing token guards every state change, so a relay that lost its lease cannot mark rows a new owner is sending.
/// A failing shard backs off with jitter. Rows are resent with the same message ID, so consumers deduplicate.
/// </summary>
public sealed class OutboxRelay : IDisposable
{
    private readonly IMessageStore _store;

    // Null under UnreadableRowPolicy.Block.
    private readonly IOutboxQuarantineStore? _quarantine;
    private readonly ITransport _transport;
    private readonly TimeProvider _time;
    private readonly RelayOptions _options;
    private ClockSkewSample? _clockSkew;
    private readonly WireProfiles _profiles;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly BackoffPolicy _backoff;
    private readonly Lease?[] _leases;
    private readonly int[] _failures;
    private readonly long[] _notBeforeTicks;

    // 1 while the shard's last attempt could not prepare a claimed row. Read by the health check and the gauge from other threads.
    private readonly int[] _unpreparable;
    private readonly Dictionary<string, ITransportSender> _senders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly TimeSpan ShutdownReleaseLimit = TimeSpan.FromSeconds(5);

    // The run loop writes these and a health check reads them from another thread, so every access is atomic.
    private long _lastCycleTicks;
    private int _consecutiveFailures;
    private string? _lastFailure;

    /// <summary>Creates a relay.</summary>
    /// <param name="store">The message store.</param>
    /// <param name="transport">The transport rows are sent through.</param>
    /// <param name="time">The clock for backoff and polling.</param>
    /// <param name="options">Settings.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about failed sends. Optional.</param>
    /// <exception cref="InvalidOperationException"><see cref="RelayOptions.UnreadableRows"/> is <see cref="UnreadableRowPolicy.Quarantine"/> and the store does not implement <see cref="IOutboxQuarantineStore"/>.</exception>
    public OutboxRelay(IMessageStore store, ITransport transport, TimeProvider time, RelayOptions options, IMeterFactory? meterFactory = null, ILogger<OutboxRelay>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Shards, 1, nameof(options));
        options.Validate();
        _store = store;
        _quarantine = options.UnreadableRows == UnreadableRowPolicy.Quarantine ? RequireQuarantine(store) : null;
        _transport = transport;
        _time = time;
        _options = options;
        _profiles = options.WireProfiles ?? new WireProfiles();
        _logger = logger;
        _telemetry = new MessagingTelemetry(meterFactory);
        _backoff = new BackoffPolicy(options.BackoffInitial, options.BackoffMax, options.Jitter);
        _leases = new Lease?[options.Shards];
        _failures = new int[options.Shards];
        _notBeforeTicks = new long[options.Shards];
        _unpreparable = new int[options.Shards];

        // Last, because a collection can call GetStatus from another thread as soon as the gauges exist.
        _telemetry.ObserveRelay(GetStatus);
    }

    /// <summary>Runs one cycle over every shard this relay can lease. A shard that failed recently is skipped until its backoff has passed.</summary>
    /// <param name="ct">Cancels the cycle. Rows claimed but not yet settled are released first.</param>
    /// <returns>What the cycle did.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<RelayCycleResult> RunOnceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int sent = 0, released = 0, lost = 0, parked = 0;
            for (var shard = 0; shard < _options.Shards; shard++)
            {
                ct.ThrowIfCancellationRequested();
                var result = await RunShardAsync(shard, ct).ConfigureAwait(false);
                sent += result.Sent;
                released += result.Released;
                lost += result.LeasesLost;
                parked += result.Parked;
            }

            RecordCycleCompleted();
            return new RelayCycleResult(sent, released, lost) { Parked = parked };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Recorded for the health check and rethrown: the caller still sees the failure.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            RecordCycleFailed(ex);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs cycles until cancelled: a short wait after a cycle that found work, a longer one after an idle cycle, and a backoff after a store failure. Releases its leases when it stops.</summary>
    /// <param name="ct">Stops the loop. Cancelling is the normal way to stop and does not throw. The cycle in progress is cancelled and its rows are released.</param>
    /// <returns>A task that completes when the loop has stopped.</returns>
    public Task RunAsync(CancellationToken ct = default) => RunLoopAsync(ct, ct);

    /// <summary>
    /// The run loop with a graceful stop. <paramref name="stop"/> ends the loop after the cycle in progress finishes and after one last
    /// cycle that sends what committed meanwhile (a consumer that was draining may have staged follow-up messages).
    /// <paramref name="abort"/> cancels the cycle in progress, releases its rows and skips the last cycle.
    /// </summary>
    internal async Task RunLoopAsync(CancellationToken stop, CancellationToken abort)
    {
        var storeFailures = 0;
        try
        {
            while (!stop.IsCancellationRequested && !abort.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    var result = await RunOnceAsync(abort).ConfigureAwait(false);
                    storeFailures = 0;
                    wait = result.Sent + result.Released + result.Parked > 0 ? _options.ActivePollInterval : _options.IdlePollInterval;
                    if (result.Sent >= _options.BatchSize)
                    {
                        wait = TimeSpan.Zero;
                    }
                }
                catch (Exception ex) when (abort.IsCancellationRequested && ex is (OperationCanceledException or ObjectDisposedException))
                {
                    // A host that failed to start cancels the loop and disposes the relay, the store and the transport without waiting for
                    // the cycle, so an object the cycle still uses can be gone. That is the end of the loop, not a failed cycle.
                    return;
                }
#pragma warning disable CA1031 // The loop must outlive a store outage; the failure is logged and retried with backoff.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    storeFailures++;
                    wait = _backoff.DelayAfter(storeFailures);
                    if (_logger is not null)
                    {
                        Log.CycleFailed(_logger, ex, _options.Instance);
                    }
                }

                if (wait > TimeSpan.Zero && !await WaitAsync(wait, stop, abort).ConfigureAwait(false))
                {
                    break;
                }
            }

            await FlushOnStopAsync(abort).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLeasesAsync().ConfigureAwait(false);
        }
    }

    // False when the loop was asked to stop during the wait.
    private async Task<bool> WaitAsync(TimeSpan wait, CancellationToken stop, CancellationToken abort)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, abort);
        try
        {
            await Task.Delay(wait, _time, either.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (either.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task FlushOnStopAsync(CancellationToken abort)
    {
        if (abort.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await RunOnceAsync(abort).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            // The stop ran out of time: the rows were released and the next relay sends them.
        }
#pragma warning disable CA1031 // A failed last cycle must not keep the host from stopping; RunOnceAsync recorded it for the health check.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger is not null)
            {
                Log.CycleFailed(_logger, ex, _options.Instance);
            }
        }
    }

    private async Task<RelayCycleResult> RunShardAsync(int shard, CancellationToken ct)
    {
        if (_time.GetUtcNow().UtcTicks < Interlocked.Read(ref _notBeforeTicks[shard]))
        {
            return default;
        }

        var lease = await EnsureLeaseAsync(shard, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return default;
        }

        var claim = new OutboxClaim(shard, _options.Instance, lease.FencingToken, _options.BatchSize, _options.LeaseTtl);
        var claimed = await _store.ClaimOutboxAsync(claim, ct).ConfigureAwait(false);
        if (claimed.Count == 0)
        {
            Volatile.Write(ref _unpreparable[shard], 0);
            return default;
        }

        try
        {
            return await SendClaimedAsync(shard, lease, claimed, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A store failure while settling can leave rows claimed under the fence this relay still holds. A claim under the same fence
            // skips them and takes later rows of their keys, so the shard waits until the claims lapse and the next claim starts at
            // the lowest unsent row.
            Interlocked.Exchange(ref _notBeforeTicks[shard], (_time.GetUtcNow() + _options.LeaseTtl).UtcTicks);
            throw;
        }
    }

    private async Task<RelayCycleResult> SendClaimedAsync(int shard, Lease lease, IReadOnlyList<ClaimedOutboxMessage> claimed, CancellationToken ct)
    {
        // Preparing rows reads data only this shard owns. A row that cannot be prepared must block this shard (a later row of the same
        // key must not overtake it) but not the other shards, so the failure stops here instead of leaving the cycle.
        if (!TryGroupByDestination(claimed, out var groups, out var failure))
        {
            return _quarantine is not null && DamagedRows(claimed) is { Count: > 0 } damaged
                ? await ParkAndSendAsync(_quarantine, shard, lease, claimed, damaged, ct).ConfigureAwait(false)
                : await IsolateUnpreparableShardAsync(shard, claimed, lease.FencingToken, failure).ConfigureAwait(false);
        }

        return await SendGroupsAsync(shard, lease, claimed, groups, ct).ConfigureAwait(false);
    }

    private async Task<RelayCycleResult> ParkAndSendAsync(
        IOutboxQuarantineStore quarantine, int shard, Lease lease, IReadOnlyList<ClaimedOutboxMessage> claimed, List<DamagedRow> damaged, CancellationToken ct)
    {
        var remaining = claimed.ToList();
        var parked = 0;
        try
        {
            foreach (var (row, problem) in damaged)
            {
                var id = "q-" + Guid.CreateVersion7(_time.GetUtcNow()).ToString("N");
                if (!await quarantine.QuarantineOutboxAsync(row, lease.FencingToken, ParkedOutboxRow.ToEntry(id, row.Message, problem), ct).ConfigureAwait(false))
                {
                    _leases[shard] = null;
                    return LostWhileParking(shard, parked);
                }

                remaining.Remove(row);
                parked++;
                _telemetry.RowQuarantined(shard);
                if (_logger is not null)
                {
                    Log.RowQuarantined(_logger, _options.Instance, shard, id);
                }
            }

            // Each move was a transaction of its own, so the lease may have lapsed since the claim.
            if (await RenewLeaseAsync(shard, lease, ct).ConfigureAwait(false) is null)
            {
                return LostWhileParking(shard, parked);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await HandBackAsync(shard, lease, remaining).ConfigureAwait(false);
            throw;
        }
#pragma warning disable CA1031 // A store failure says nothing about the row: it keeps its place and blocks the shard, and the other shards go on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger is not null)
            {
                Log.RowNotQuarantined(_logger, ex, _options.Instance, shard);
            }

            return await BlockShardAsync(shard, remaining, lease.FencingToken).ConfigureAwait(false) with { Parked = parked };
        }

        var result = TryGroupByDestination(remaining, out var groups, out var failure)
            ? await SendGroupsAsync(shard, lease, remaining, groups, ct).ConfigureAwait(false)
            : await IsolateUnpreparableShardAsync(shard, remaining, lease.FencingToken, failure).ConfigureAwait(false);
        return result with { Parked = parked };
    }

    private RelayCycleResult LostWhileParking(int shard, int parked)
    {
        _telemetry.LeaseLost(shard);
        return new RelayCycleResult(0, 0, 1) { Parked = parked };
    }

    private async Task<RelayCycleResult> SendGroupsAsync(int shard, Lease lease, IReadOnlyList<ClaimedOutboxMessage> claimed, List<List<Prepared>> groups, CancellationToken ct)
    {
        Volatile.Write(ref _unpreparable[shard], 0);
        var unsettled = claimed.Select(c => c.Sequence).ToHashSet();
        int sent = 0, released = 0, lost = 0;
        var failed = false;
        try
        {
            for (var g = 0; g < groups.Count; g++)
            {
                // The claim renewed the lease; each later batch renews it again, so a slow batch cannot let the lease lapse under the next.
                if (g > 0 && await RenewLeaseAsync(shard, lease, ct).ConfigureAwait(false) is null)
                {
                    lost++;
                    _telemetry.LeaseLost(shard);
                    break;
                }

                var outcome = await SendGroupAsync(groups[g], lease.FencingToken, shard, unsettled, ct).ConfigureAwait(false);
                sent += outcome.Sent;
                released += outcome.Released;
                failed |= outcome.Failed;
                if (outcome.LeaseLost)
                {
                    lost++;
                    _telemetry.LeaseLost(shard);
                    _leases[shard] = null;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await HandBackAsync(shard, lease, claimed.Where(c => unsettled.Contains(c.Sequence)).ToArray()).ConfigureAwait(false);
            throw;
        }

        if (sent > 0)
        {
            _telemetry.RelaySent(sent, shard);
        }

        if (failed)
        {
            BackOff(shard);
        }
        else if (lost == 0)
        {
            _failures[shard] = 0;
        }

        return new RelayCycleResult(sent, released, lost);
    }

    // After a cancellation: hands the rows and the lease back at once so the next relay does not wait for them to lapse.
    private async Task HandBackAsync(int shard, Lease lease, IReadOnlyList<ClaimedOutboxMessage> rows)
    {
        if (rows.Count > 0)
        {
            await TryBoundedAsync(token => _store.ReleaseOutboxAsync(rows, lease.FencingToken, "cancelled", token).AsTask(), "release the claimed rows").ConfigureAwait(false);
        }

        await ReleaseLeaseAsync(shard).ConfigureAwait(false);
    }

    private Task<RelayCycleResult> IsolateUnpreparableShardAsync(int shard, IReadOnlyList<ClaimedOutboxMessage> claimed, long fence, Exception failure)
    {
        if (_logger is not null)
        {
            Log.ShardUnpreparable(_logger, failure, _options.Instance, shard);
        }

        return BlockShardAsync(shard, claimed, fence);
    }

    private async Task<RelayCycleResult> BlockShardAsync(int shard, IReadOnlyList<ClaimedOutboxMessage> claimed, long fence)
    {
        Volatile.Write(ref _unpreparable[shard], 1);
        _telemetry.ShardFailed(shard);

        // Hand the batch back at once: the rows would otherwise stay claimed until the claim lapses, delaying rows that could be sent
        // after the operator repairs the bad one.
        var released = await _store.ReleaseOutboxAsync(claimed, fence, "unpreparable-row", CancellationToken.None).ConfigureAwait(false);
        BackOff(shard);
        return new RelayCycleResult(0, released, 0);
    }

    private void BackOff(int shard)
    {
        _failures[shard]++;
        Interlocked.Exchange(ref _notBeforeTicks[shard], (_time.GetUtcNow() + _backoff.DelayAfter(_failures[shard])).UtcTicks);
    }

    private async Task<GroupOutcome> SendGroupAsync(List<Prepared> group, long fence, int shard, HashSet<long> unsettled, CancellationToken ct)
    {
        var destination = group[0].Row.Message.Destination;
        var accepted = group.Count;
        string? failure = null;
        var batch = group.Select(g => g.Envelope).ToArray();
        using var activity = MessagingActivities.StartSend(destination, group.Select(g => g.StoredHeaders).ToArray());
        var started = _time.GetTimestamp();
        var elapsed = TimeSpan.Zero;
        var limit = _options.LeaseTtl / 2;
        using var timeout = new CancellationTokenSource(limit, _time);
        using var send = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var sender = await GetSenderAsync(destination, send.Token).ConfigureAwait(false);
            if (_options.ClaimCheck is { } claimCheck)
            {
                await claimCheck.StoreLargeAsync(destination, batch, _transport.Capabilities.MaxMessageBytes, send.Token).ConfigureAwait(false);
            }

            await sender.SendBatchAsync(batch, send.Token).ConfigureAwait(false);
            elapsed = _time.GetElapsedTime(started);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var ex = new TimeoutException($"Sending {group.Count} messages to {destination} took longer than {limit}, half the relay lease.");
            accepted = 0;
            failure = nameof(TimeoutException);
            MarkFailed(activity, ex);
            LogFailure(ex);
        }
        catch (SendBatchException ex)
        {
            // Only the rows before the first failure count as accepted. Later ones are resent so a key order never inverts.
            elapsed = _time.GetElapsedTime(started);
            accepted = ex.FailedIndexes.Count == 0 ? group.Count : Math.Clamp(ex.FailedIndexes.Min(), 0, group.Count);
            failure = ex.InnerException?.GetType().Name ?? nameof(SendBatchException);
            MarkFailed(activity, ex);
            LogFailure(ex);
            CheckPrefix(ex.FailedIndexes, accepted, group.Count, destination);
        }
#pragma warning disable CA1031 // Any transport failure means the outcome is unknown: release the rows and back off.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            accepted = 0;
            failure = ex.GetType().Name;
            MarkFailed(activity, ex);
            LogFailure(ex);
        }

        var sent = 0;
        if (accepted > 0)
        {
            var rows = group.Take(accepted).Select(g => g.Row).ToArray();
            var marked = await _store.MarkSentAsync(rows, fence, CancellationToken.None).ConfigureAwait(false);
            unsettled.ExceptWith(rows.Select(r => r.Sequence));
            if (marked > rows.Length)
            {
                throw new InvalidOperationException(
                    $"{_store.GetType().Name} marked {marked} outbox rows sent when given {rows.Length} claimed rows. A store must match each row by its sequence and fence.");
            }

            if (marked < rows.Length)
            {
                return new GroupOutcome(marked, 0, failure is not null, LeaseLost: true);
            }

            sent = marked;
            RecordAccepted(group, accepted, destination, shard, elapsed);
        }

        var released = 0;
        if (accepted < group.Count)
        {
            var rows = group.Skip(accepted).Select(g => g.Row).ToArray();
            released = await _store.ReleaseOutboxAsync(rows, fence, failure ?? "unknown", CancellationToken.None).ConfigureAwait(false);
            unsettled.ExceptWith(rows.Select(r => r.Sequence));
        }

        return new GroupOutcome(sent, released, failure is not null, LeaseLost: false);
    }

    private void CheckPrefix(IReadOnlyList<int> failed, int firstFailed, int count, string destination)
    {
        var suffix = failed.Where(i => i >= firstFailed && i < count).Distinct().Count();
        if (suffix != count - firstFailed && _logger is not null)
        {
            Log.SenderAcceptedAfterAFailure(_logger, _options.Instance, destination, string.Join(',', failed), count);
        }
    }

    private static void MarkFailed(Activity? activity, Exception ex)
    {
        activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        activity?.AddException(ex);
    }

    // Counted after the mark succeeded, so a lease lost between send and mark reports no sent rows and no latency for them.
    private void RecordAccepted(List<Prepared> group, int accepted, string destination, int shard, TimeSpan elapsed)
    {
        _telemetry.RelayBatchSent(destination, accepted, elapsed.TotalSeconds);
        var resent = 0;
        var now = _time.GetUtcNow();
        var measureLatency = _telemetry.RelayLatencyEnabled;
        for (var i = 0; i < accepted; i++)
        {
            if (group[i].Row.Attempts > 0)
            {
                resent++;
            }

            if (measureLatency)
            {
                _telemetry.RelayLatency(destination, (now - group[i].StagedAt).TotalSeconds);
            }
        }

        if (resent > 0)
        {
            _telemetry.RelayResent(resent, shard);
        }
    }

    private static IOutboxQuarantineStore RequireQuarantine(IMessageStore store) =>
        store as IOutboxQuarantineStore
        ?? throw new InvalidOperationException(
            $"RelayOptions.UnreadableRows is Quarantine, but {store.GetType().Name} cannot move an outbox row to the quarantine (it does not implement IOutboxQuarantineStore). Use a store that does, as the in-memory, PostgreSQL and EF Core stores do, or leave UnreadableRows at Block.");

    private static List<DamagedRow> DamagedRows(IReadOnlyList<ClaimedOutboxMessage> claimed)
    {
        var damaged = new List<DamagedRow>();
        foreach (var row in claimed)
        {
            if (EnvelopeFormat.IsDamaged(row.Message.Envelope.Span, out var problem))
            {
                damaged.Add(new DamagedRow(row, problem));
            }
        }

        return damaged;
    }

    private bool TryGroupByDestination(
        IReadOnlyList<ClaimedOutboxMessage> claimed, [NotNullWhen(true)] out List<List<Prepared>>? groups, [NotNullWhen(false)] out Exception? failure)
    {
        try
        {
            groups = GroupByDestination(claimed);
            failure = null;
            return true;
        }
#pragma warning disable CA1031 // Any failure to prepare a row blocks only this shard: it is logged and counted, the rows are released and the shard backs off.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            groups = null;
            failure = ex;
            return false;
        }
    }

    private List<List<Prepared>> GroupByDestination(IReadOnlyList<ClaimedOutboxMessage> claimed)
    {
        var groups = new List<List<Prepared>>();
        var index = new Dictionary<string, List<Prepared>>(StringComparer.Ordinal);
        foreach (var row in claimed)
        {
            if (!index.TryGetValue(row.Message.Destination, out var group))
            {
                group = [];
                index[row.Message.Destination] = group;
                groups.Add(group);
            }

            group.Add(ToPrepared(row, _profiles));
        }

        return groups;
    }

    private static Prepared ToPrepared(ClaimedOutboxMessage row, WireProfiles profiles)
    {
        var message = row.Message;
        if (!EnvelopeFormat.TryRead(message.Envelope.Span, out var header, out var error))
        {
            throw new InvalidOperationException($"Outbox row {message.MessageId} has an unreadable envelope: {error}");
        }

        var envelope = OutgoingEnvelopes.From(header, profiles.For(message.Destination).Write(header, message.Payload));
        return new Prepared(row, envelope, header.Time, header.Headers);
    }

    private async ValueTask<ITransportSender> GetSenderAsync(string destination, CancellationToken ct)
    {
        if (!_senders.TryGetValue(destination, out var sender))
        {
            sender = await _transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Shards = _options.Shards, Ordered = _options.OrderedDestinations.Contains(destination) }, ct).ConfigureAwait(false);
            _senders[destination] = sender;
        }

        return sender;
    }

    private async Task<Lease?> RenewLeaseAsync(int shard, Lease held, CancellationToken ct)
    {
        var renewed = await _store.Leases.RenewAsync(held, _options.LeaseTtl, ct).ConfigureAwait(false);
        _leases[shard] = renewed;
        return renewed;
    }

    private async Task<Lease?> EnsureLeaseAsync(int shard, CancellationToken ct)
    {
        var resource = "relay:" + shard;
        if (_leases[shard] is { } held)
        {
            var renewed = await _store.Leases.RenewAsync(held, _options.LeaseTtl, ct).ConfigureAwait(false);
            if (renewed is not null)
            {
                _leases[shard] = renewed;
                return renewed;
            }

            _leases[shard] = null;
        }

        var acquired = await _store.Leases.TryAcquireAsync(resource, _options.Instance, _options.LeaseTtl, ct).ConfigureAwait(false);
        _leases[shard] = acquired;
        return acquired;
    }

    private async Task ReleaseLeasesAsync()
    {
        for (var shard = 0; shard < _leases.Length; shard++)
        {
            await ReleaseLeaseAsync(shard).ConfigureAwait(false);
        }
    }

    private async Task ReleaseLeaseAsync(int shard)
    {
        if (_leases[shard] is { } lease)
        {
            _leases[shard] = null;
            await TryBoundedAsync(token => _store.Leases.ReleaseAsync(lease, token).AsTask(), "release a shard lease").ConfigureAwait(false);
        }
    }

    // Runs while the relay stops, after its token is cancelled, so it needs its own limit. A release that fails or hangs only delays
    // the next owner until the lease or claim lapses; it must not stop the remaining releases or fail the stop.
    private async Task TryBoundedAsync(Func<CancellationToken, Task> release, string what)
    {
        using var timeout = new CancellationTokenSource(ShutdownReleaseLimit, _time);
        try
        {
            await release(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best effort: the claim and lease lapse on their own.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (_logger is not null)
            {
                Log.ReleaseFailed(_logger, ex, _options.Instance, what);
            }
        }
    }

    private void LogFailure(Exception ex)
    {
        if (_logger is not null)
        {
            Log.SendFailed(_logger, ex, _options.Instance);
        }
    }

    internal void ReportClockSkew(ClockSkewSample sample) => Volatile.Write(ref _clockSkew, sample);

    internal RelayStatus GetStatus()
    {
        var now = _time.GetUtcNow();
        var lastTicks = Interlocked.Read(ref _lastCycleTicks);
        var held = 0;
        var backingOff = 0;
        var failing = 0;
        for (var shard = 0; shard < _leases.Length; shard++)
        {
            if (Volatile.Read(ref _leases[shard]) is not null)
            {
                held++;
            }

            if (Interlocked.Read(ref _notBeforeTicks[shard]) > now.UtcTicks)
            {
                backingOff++;
            }

            failing += Volatile.Read(ref _unpreparable[shard]);
        }

        return new RelayStatus(
            now,
            lastTicks == 0 ? null : new DateTimeOffset(lastTicks, TimeSpan.Zero),
            Volatile.Read(ref _consecutiveFailures),
            Volatile.Read(ref _lastFailure),
            _leases.Length,
            held,
            backingOff,
            failing,
            _options.LeaseTtl)
        {
            ClockSkew = Volatile.Read(ref _clockSkew),
        };
    }

    private void RecordCycleCompleted()
    {
        Interlocked.Exchange(ref _lastCycleTicks, _time.GetUtcNow().UtcTicks);
        Volatile.Write(ref _consecutiveFailures, 0);
        Volatile.Write(ref _lastFailure, null);
    }

    private void RecordCycleFailed(Exception ex)
    {
        Volatile.Write(ref _lastFailure, ex.GetType().Name);
        Interlocked.Increment(ref _consecutiveFailures);
    }

    /// <summary>Releases the cycle gate. Stop <see cref="RunAsync"/> first.</summary>
    public void Dispose() => _gate.Dispose();

    private readonly record struct Prepared(ClaimedOutboxMessage Row, OutgoingEnvelope Envelope, DateTimeOffset StagedAt, IReadOnlyDictionary<string, string> StoredHeaders);

    private readonly record struct DamagedRow(ClaimedOutboxMessage Row, string Problem);

    private readonly record struct GroupOutcome(int Sent, int Released, bool Failed, bool LeaseLost);

}
