using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>The outbox backlog as last measured: rows due and unsent, and how long the oldest has waited.</summary>
internal readonly record struct OutboxBacklogSample(long Pending, double OldestAgeSeconds);

/// <summary>
/// Measures the outbox backlog on an interval and keeps the last result for the gauges. A gauge callback is synchronous and may run
/// on a collector thread, and a store query is neither: sampling in the background keeps the query off the collector and bounds its cost
/// to one query per interval per instance, however often the backend scrapes. A failed sample keeps the previous value and is logged.
/// </summary>
internal sealed class OutboxBacklogSampler(
    IMessageStore store,
    MessagingHostOptions options,
    MessagingTelemetry telemetry,
    TimeProvider time,
    ILogger<OutboxBacklogSampler>? logger = null) : IHostedService, IDisposable
{
    private readonly PeriodicLoop _loop = new();
    private OutboxBacklogSample? _last;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (store is not IOutboxBacklogStore backlog || options.BacklogSampleInterval <= TimeSpan.Zero)
        {
            // A store without the query reports no gauge value, rather than a zero that would read as an empty outbox.
            return Task.CompletedTask;
        }

        telemetry.ObserveOutboxBacklog(() => _last);
        _loop.Start(time, stop => SampleAsync(backlog, stop), () => options.BacklogSampleInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _loop.StopAsync(cancellationToken);

    public void Dispose() => _loop.Dispose();

    private async Task SampleAsync(IOutboxBacklogStore backlog, CancellationToken stop)
    {
        try
        {
            var result = await backlog.GetOutboxBacklogAsync(stop).ConfigureAwait(false);
            var age = result.OldestDueAt is { } due ? Math.Max(0, (time.GetUtcNow() - due).TotalSeconds) : 0;
            _last = new OutboxBacklogSample(result.Pending, age);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The gauge keeps its last value; the next interval asks again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                BacklogLog.SampleFailed(logger, ex);
            }
        }
    }
}

internal static partial class BacklogLog
{
    [LoggerMessage(EventId = 340, Level = LogLevel.Warning, Message = "Sampling the outbox backlog failed; the gauges keep the last value.")]
    public static partial void SampleFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 341, Level = LogLevel.Warning, Message = "Sampling the backlog of consumer {Consumer} failed; its gauge keeps the last value.")]
    public static partial void ConsumerSampleFailed(ILogger logger, Exception exception, string consumer);
}

/// <summary>Holds the last backlog each receiver reported, for the consumer backlog gauge.</summary>
internal sealed class ConsumerBacklogs
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _values = new(StringComparer.Ordinal);

    public void Set(string consumer, long value) => _values[consumer] = value;

    public void Remove(string consumer) => _values.TryRemove(consumer, out _);

    public IReadOnlyList<KeyValuePair<string, long>> Snapshot() => [.. _values];
}
