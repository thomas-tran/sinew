using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Runs one cycle, waits the interval and repeats until stopped. The cycle handles its own failures: one that throws other than
/// by cancellation ends the loop. The interval is read again after every cycle.
/// </summary>
internal sealed class PeriodicLoop : IDisposable
{
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public void Start(TimeProvider time, Func<CancellationToken, Task> cycle, Func<TimeSpan> interval)
    {
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        _loop = Task.Run(() => RunAsync(time, cycle, interval, stop), CancellationToken.None);
    }

    /// <summary>Cancels the loop and waits for it to end. Does nothing when the loop was never started or is already disposed.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (_loop is null || _stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Cancels the loop without waiting for it.</summary>
    /// <remarks>The source is not disposed, because the loop may still use its token. Without a timer it holds nothing to release.</remarks>
    public void Dispose()
    {
        _stop?.Cancel();
        _stop = null;
        _loop = null;
    }

    private static async Task RunAsync(TimeProvider time, Func<CancellationToken, Task> cycle, Func<TimeSpan> interval, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await cycle(stop).ConfigureAwait(false);
                await Task.Delay(interval(), time, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
    }
}
