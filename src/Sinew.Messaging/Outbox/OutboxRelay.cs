using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="OutboxRelay"/>.</summary>
public sealed class RelayOptions
{
    /// <summary>A name unique to this relay process. Defaults to a random value.</summary>
    public string Instance { get; set; } = "relay-" + Guid.NewGuid().ToString("N");

    /// <summary>The number of outbox shards. Must match <see cref="MessageStager.Shards"/>.</summary>
    public int Shards { get; set; } = 1;

    /// <summary>The most rows sent per shard and cycle.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>How long a shard lease and the row claims under it hold. Renewed every cycle.</summary>
    public TimeSpan LeaseTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay after the first failed send of a shard.</summary>
    public TimeSpan BackoffInitial { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest delay between attempts of a failing shard.</summary>
    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Returns a value from 0 to 1 that spreads backoff delays. Defaults to a random value; tests set a constant.</summary>
    public Func<double>? Jitter { get; set; }

    /// <summary>The wait between cycles after a cycle that found work.</summary>
    public TimeSpan ActivePollInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The wait between cycles after a cycle that found nothing.</summary>
    public TimeSpan IdlePollInterval { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>What one relay cycle did.</summary>
/// <param name="Sent">Rows the broker accepted and the store marked sent.</param>
/// <param name="Released">Rows given back for a later attempt after a send failure.</param>
/// <param name="LeasesLost">Shards whose lease was lost before the sent rows could be marked.</param>
public readonly record struct RelayCycleResult(int Sent, int Released, int LeasesLost);

/// <summary>
/// Sends committed outbox rows to the transport at least once. Each shard is sent by one lease holder at a time; the lease's
/// fencing token guards every state change, so a relay that lost its lease cannot mark rows a new owner is sending.
/// A failing shard backs off with jitter. Rows are resent with the same message ID, so consumers deduplicate.
/// </summary>
public sealed class OutboxRelay : IDisposable
{
    private readonly IMessageStore _store;
    private readonly ITransport _transport;
    private readonly TimeProvider _time;
    private readonly RelayOptions _options;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly BackoffPolicy _backoff;
    private readonly Lease?[] _leases;
    private readonly int[] _failures;
    private readonly DateTimeOffset[] _notBefore;
    private readonly Dictionary<string, ISender> _senders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a relay.</summary>
    /// <param name="store">The message store.</param>
    /// <param name="transport">The transport rows are sent through.</param>
    /// <param name="time">The clock for backoff and polling.</param>
    /// <param name="options">Settings.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about failed sends. Optional.</param>
    public OutboxRelay(IMessageStore store, ITransport transport, TimeProvider time, RelayOptions options, IMeterFactory? meterFactory = null, ILogger<OutboxRelay>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Shards, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options));
        _store = store;
        _transport = transport;
        _time = time;
        _options = options;
        _logger = logger;
        _telemetry = new MessagingTelemetry(meterFactory);
        _backoff = new BackoffPolicy(options.BackoffInitial, options.BackoffMax, options.Jitter);
        _leases = new Lease?[options.Shards];
        _failures = new int[options.Shards];
        _notBefore = new DateTimeOffset[options.Shards];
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
            int sent = 0, released = 0, lost = 0;
            for (var shard = 0; shard < _options.Shards; shard++)
            {
                ct.ThrowIfCancellationRequested();
                var result = await RunShardAsync(shard, ct).ConfigureAwait(false);
                sent += result.Sent;
                released += result.Released;
                lost += result.LeasesLost;
            }

            return new RelayCycleResult(sent, released, lost);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs cycles until cancelled: a short wait after a cycle that found work, a longer one after an idle cycle, and a backoff after a store failure. Releases its leases when it stops.</summary>
    /// <param name="ct">Stops the loop. Cancelling is the normal way to stop and does not throw.</param>
    /// <returns>A task that completes when the loop has stopped.</returns>
    public async Task RunAsync(CancellationToken ct = default)
    {
        var storeFailures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    var result = await RunOnceAsync(ct).ConfigureAwait(false);
                    storeFailures = 0;
                    wait = result.Sent + result.Released > 0 ? _options.ActivePollInterval : _options.IdlePollInterval;
                    if (result.Sent >= _options.BatchSize)
                    {
                        wait = TimeSpan.Zero;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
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

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
        finally
        {
            await ReleaseLeasesAsync().ConfigureAwait(false);
        }
    }

    private async Task<RelayCycleResult> RunShardAsync(int shard, CancellationToken ct)
    {
        if (_time.GetUtcNow() < _notBefore[shard])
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
            return default;
        }

        var unsettled = claimed.Select(c => c.Message.MessageId).ToHashSet();
        int sent = 0, released = 0, lost = 0;
        var failed = false;
        try
        {
            foreach (var group in GroupByDestination(claimed))
            {
                var outcome = await SendGroupAsync(group, lease.FencingToken, shard, unsettled, ct).ConfigureAwait(false);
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
            // Hand the rows back at once so the next relay does not wait for the claim to lapse, then let the caller see the cancellation.
            if (unsettled.Count > 0)
            {
                await _store.ReleaseOutboxAsync(unsettled.ToArray(), lease.FencingToken, "cancelled", CancellationToken.None).ConfigureAwait(false);
            }

            await ReleaseLeaseAsync(shard).ConfigureAwait(false);
            throw;
        }

        if (sent > 0)
        {
            _telemetry.RelaySent(sent, shard);
        }

        if (failed)
        {
            _failures[shard]++;
            _notBefore[shard] = _time.GetUtcNow() + _backoff.DelayAfter(_failures[shard]);
        }
        else if (lost == 0)
        {
            _failures[shard] = 0;
        }

        return new RelayCycleResult(sent, released, lost);
    }

    private async Task<GroupOutcome> SendGroupAsync(List<(ClaimedOutboxMessage Row, OutgoingEnvelope Envelope)> group, long fence, int shard, HashSet<Guid> unsettled, CancellationToken ct)
    {
        var accepted = group.Count;
        string? failure = null;
        try
        {
            var sender = await GetSenderAsync(group[0].Row.Message.Destination, ct).ConfigureAwait(false);
            var batch = group.Select(g => g.Envelope).ToArray();
            await sender.SendBatchAsync(batch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SendBatchException ex)
        {
            // Only the rows before the first failure count as accepted. Later ones are resent so a key's order never inverts.
            accepted = ex.FailedIndexes.Count == 0 ? group.Count : Math.Clamp(ex.FailedIndexes.Min(), 0, group.Count);
            failure = ex.InnerException?.GetType().Name ?? nameof(SendBatchException);
            LogFailure(ex);
        }
#pragma warning disable CA1031 // Any transport failure means the outcome is unknown: release the rows and back off.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            accepted = 0;
            failure = ex.GetType().Name;
            LogFailure(ex);
        }

        var sent = 0;
        if (accepted > 0)
        {
            var ids = group.Take(accepted).Select(g => g.Row.Message.MessageId).ToArray();
            var marked = await _store.MarkSentAsync(ids, fence, CancellationToken.None).ConfigureAwait(false);
            foreach (var id in ids)
            {
                unsettled.Remove(id);
            }

            if (marked < ids.Length)
            {
                return new GroupOutcome(marked, 0, failure is not null, LeaseLost: true);
            }

            sent = marked;
        }

        var released = 0;
        if (accepted < group.Count)
        {
            var ids = group.Skip(accepted).Select(g => g.Row.Message.MessageId).ToArray();
            released = await _store.ReleaseOutboxAsync(ids, fence, failure ?? "unknown", CancellationToken.None).ConfigureAwait(false);
            foreach (var id in ids)
            {
                unsettled.Remove(id);
            }
        }

        return new GroupOutcome(sent, released, failure is not null, LeaseLost: false);
    }

    private static List<List<(ClaimedOutboxMessage Row, OutgoingEnvelope Envelope)>> GroupByDestination(IReadOnlyList<ClaimedOutboxMessage> claimed)
    {
        var groups = new List<List<(ClaimedOutboxMessage, OutgoingEnvelope)>>();
        var index = new Dictionary<string, List<(ClaimedOutboxMessage, OutgoingEnvelope)>>(StringComparer.Ordinal);
        foreach (var row in claimed)
        {
            if (!index.TryGetValue(row.Message.Destination, out var group))
            {
                group = [];
                index[row.Message.Destination] = group;
                groups.Add(group);
            }

            group.Add((row, ToEnvelope(row.Message)));
        }

        return groups;
    }

    private static OutgoingEnvelope ToEnvelope(OutboxMessage message)
    {
        if (!EnvelopeFormat.TryRead(message.Envelope, out var header, out var error))
        {
            throw new InvalidOperationException($"Outbox row {message.MessageId} has an unreadable envelope: {error}");
        }

        return new OutgoingEnvelope(
            header.Id,
            header.Contract.Name,
            header.Source,
            header.Tenant,
            header.OrderingKey,
            header.Subject,
            DeliverAt: null,
            header.ExpiresAt,
            header.ContentType,
            CloudEventsHeaders.Write(header),
            message.Payload);
    }

    private async ValueTask<ISender> GetSenderAsync(string destination, CancellationToken ct)
    {
        if (!_senders.TryGetValue(destination, out var sender))
        {
            sender = await _transport.CreateSenderAsync(new RouteDescriptor { Route = destination, Destination = destination, Shards = _options.Shards }, ct).ConfigureAwait(false);
            _senders[destination] = sender;
        }

        return sender;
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
            await _store.Leases.ReleaseAsync(lease, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void LogFailure(Exception ex)
    {
        if (_logger is not null)
        {
            Log.SendFailed(_logger, ex, _options.Instance);
        }
    }

    /// <summary>Releases the cycle gate. Stop <see cref="RunAsync"/> first.</summary>
    public void Dispose() => _gate.Dispose();

    private readonly record struct GroupOutcome(int Sent, int Released, bool Failed, bool LeaseLost);

}
