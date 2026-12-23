using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>How far the clock of this host is from the database clock.</summary>
/// <param name="Skew">Host time minus database time: positive when this host is ahead.</param>
/// <param name="Error">How far <paramref name="Skew"/> can be off: half of the round trip.</param>
/// <param name="Limit">The skew that is accepted.</param>
internal sealed record ClockSkewSample(TimeSpan Skew, TimeSpan Error, TimeSpan Limit)
{
    /// <summary>Whether the skew is over the limit even if the measurement is off by all of <see cref="Error"/>.</summary>
    public bool IsOverLimit => Skew.Duration() - Error > Limit;
}

/// <summary>
/// Compares this host's clock with the database clock on an interval. Every lease and due time uses the calling host's clock, so two
/// hosts that disagree by more than a lease's remaining life can both send its rows. Two hosts are never further apart than the sum of
/// their distances to the database they share.
/// </summary>
internal sealed class ClockSkewProbe(
    IMessageStore store,
    MessagingHostOptions options,
    RelayOptions relayOptions,
    MessagingTelemetry telemetry,
    TimeProvider time,
    OutboxRelay? relay = null,
    ILogger<ClockSkewProbe>? logger = null) : IHostedService, IDisposable
{
    // The first query of a cold pool opens a connection, which would make the round trip, and so the error, far too large.
    private const int Samples = 3;

    // The documented limit between two hosts is a sixth of the lease. Each may be half of that away from the database.
    private const int LeaseShare = 12;

    private readonly PeriodicLoop _loop = new();
    private volatile ClockSkewSample? _last;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A store without a server clock reports no value, rather than a zero that would read as a clock that was checked.
        if (store is IStoreClock clock && options.ClockProbeInterval > TimeSpan.Zero)
        {
            telemetry.ObserveClockSkew(() => _last?.Skew.TotalSeconds);
            _loop.Start(time, stop => ProbeAsync(clock, stop), () => options.ClockProbeInterval);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _loop.StopAsync(cancellationToken);

    public void Dispose() => _loop.Dispose();

    private async Task ProbeAsync(IStoreClock clock, CancellationToken stop)
    {
        try
        {
            var limit = options.MaxClockSkew ?? relayOptions.LeaseTtl / LeaseShare;
            ClockSkewSample? best = null;
            for (var i = 0; i < Samples; i++)
            {
                var sample = await MeasureAsync(clock, limit, stop).ConfigureAwait(false);
                if (best is null || sample.Error < best.Error)
                {
                    best = sample;
                }
            }

            _last = best;
            relay?.ReportClockSkew(best!);
            if (best!.IsOverLimit && logger is not null)
            {
                ClockSkewLog.OverLimit(logger, best.Skew, best.Error, best.Limit);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A store outage is reported by the relay and the store check. The last measurement stays.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                ClockSkewLog.ProbeFailed(logger, ex);
            }
        }
    }

    private async Task<ClockSkewSample> MeasureAsync(IStoreClock clock, TimeSpan limit, CancellationToken stop)
    {
        var before = time.GetUtcNow();
        var started = time.GetTimestamp();
        var storeTime = await clock.GetStoreTimeAsync(stop).ConfigureAwait(false);
        var half = time.GetElapsedTime(started) / 2;
        return new ClockSkewSample(before + half - storeTime, half, limit);
    }
}

internal static partial class ClockSkewLog
{
    [LoggerMessage(EventId = 342, Level = LogLevel.Warning, Message = "The clock of this host is {Skew} away from the database clock (measured to {Error}, limit {Limit}). Leases and due times use the host clock: messages can be sent early, late or twice. Check the time service of this host.")]
    public static partial void OverLimit(ILogger logger, TimeSpan skew, TimeSpan error, TimeSpan limit);

    [LoggerMessage(EventId = 343, Level = LogLevel.Warning, Message = "Comparing the host clock with the database clock failed; the last measurement is kept.")]
    public static partial void ProbeFailed(ILogger logger, Exception exception);
}
