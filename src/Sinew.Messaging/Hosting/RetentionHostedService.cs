using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>What one retention cycle deleted, per kind of row.</summary>
internal readonly record struct RetentionCycle(int Outbox, int Inbox, int Quarantine, int Receipts);

/// <summary>
/// Runs one retention cycle: for each kind the options enable, deletes in batches until a batch comes back short or the per-cycle
/// limit is reached. A failure in one kind is logged and counted and does not stop the others, because the kinds are independent and
/// a deadlock on one table says nothing about another.
/// </summary>
internal sealed class RetentionRunner(IRetentionStore store, RetentionOptions options, MessagingTelemetry telemetry, ILogger? logger = null)
{
    public async Task<RetentionCycle> RunCycleAsync(CancellationToken ct)
    {
        var outbox = options.SentOutbox is { } sent
            ? await RunKindAsync("outbox", (max, token) => store.DeleteSentOutboxAsync(sent, max, token), ct).ConfigureAwait(false) : 0;
        var inbox = options.Inbox is { } window
            ? await RunKindAsync("inbox", (max, token) => store.DeleteInboxAsync(window, max, token), ct).ConfigureAwait(false) : 0;
        var quarantine = options.ResolvedQuarantine is { } resolved
            ? await RunKindAsync("quarantine", (max, token) => store.DeleteResolvedQuarantineAsync(resolved, max, token), ct).ConfigureAwait(false) : 0;
        var receipts = options.ExpiredReceipts
            ? await RunKindAsync("receipt", store.DeleteExpiredReceiptsAsync, ct).ConfigureAwait(false) : 0;
        return new RetentionCycle(outbox, inbox, quarantine, receipts);
    }

    private async Task<int> RunKindAsync(string kind, Func<int, CancellationToken, ValueTask<int>> deleteBatch, CancellationToken ct)
    {
        var total = 0;
        try
        {
            for (var batch = 0; batch < options.MaxBatchesPerCycle; batch++)
            {
                var deleted = await deleteBatch(options.BatchSize, ct).ConfigureAwait(false);
                total += deleted;

                // Counted per batch, so the metric moves while a long backlog is being worked off, and a failure later in the cycle
                // does not hide what was already deleted.
                if (deleted > 0)
                {
                    telemetry.RetentionDeleted(kind, deleted);
                }

                if (deleted < options.BatchSize)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Retention must outlive a store outage or a deadlock; the next cycle tries again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            telemetry.RetentionFailed(kind);
            if (logger is not null)
            {
                RetentionLog.Failed(logger, ex, kind);
            }
        }

        return total;
    }
}

/// <summary>Runs <see cref="RetentionRunner"/> every <see cref="RetentionOptions.Interval"/> for the life of the host.</summary>
internal sealed class RetentionHostedService(
    IMessageStore store,
    RetentionOptions options,
    MessagingTelemetry telemetry,
    TimeProvider time,
    ILogger<RetentionHostedService>? logger = null) : IHostedService, IDisposable
{
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Found at start, not at the first cycle: a retention setting that silently does nothing is worse than a host that refuses to start.
        if (store is not IRetentionStore retention)
        {
            throw new InvalidOperationException(
                $"UseRetention() is set, but the message store ({store.GetType().Name}) does not support retention (it does not implement IRetentionStore). Use a store that does (the in-memory, PostgreSQL and EF Core stores do), or remove UseRetention().");
        }

        var runner = new RetentionRunner(retention, options, telemetry, logger);
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        _loop = Task.Run(() => RunAsync(runner, stop), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_loop is null || _stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _stop?.Dispose();

    private async Task RunAsync(RetentionRunner runner, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await runner.RunCycleAsync(stop).ConfigureAwait(false);
                await Task.Delay(options.Interval, time, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
    }
}

internal static partial class RetentionLog
{
    [LoggerMessage(EventId = 310, Level = LogLevel.Warning, Message = "Retention of {Kind} rows failed; it runs again at the next interval.")]
    public static partial void Failed(ILogger logger, Exception exception, string kind);
}
