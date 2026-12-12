using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>
/// Asks the transport to extend the lease of every message in a set, on one timer, for as long as the set is not empty. A consumer that
/// holds messages longer than one handler call (a batch that is still filling, a message waiting behind another of its ordering key)
/// cannot rely on the transport renewing for it: the transport only knows the sink has not answered, and some brokers renew only on request.
/// One loop serves the whole set, so a batch of a hundred is not a hundred timers. A failed request is logged and does not stop the
/// loop: the transport's own lease handling still applies, and losing the lease is counted there.
/// </summary>
internal sealed class LeaseKeeper(TimeProvider time, TimeSpan interval, ILogger? logger, string consumer)
{
    private readonly object _gate = new();

    // Protects _held and _loop. Reference equality: a message handle is an identity, whatever Equals a transport gives it.
    private readonly HashSet<IReceivedMessage> _held = new(ReferenceEqualityComparer.Instance);
    private Task? _loop;

    public void Add(IReceivedMessage message)
    {
        lock (_gate)
        {
            _held.Add(message);
            if (_loop is null)
            {
                // The timer exists before this returns, so a caller that advances a fake clock right after Add cannot miss the first tick.
                _loop = RunAsync(new PeriodicTimer(interval, time));
            }
        }
    }

    public void Remove(IReceivedMessage message)
    {
        lock (_gate)
        {
            _held.Remove(message);
        }
    }

    /// <summary>Completes once nothing is held and the loop has ended. For tests.</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return _loop ?? Task.CompletedTask;
        }
    }

    private async Task RunAsync(PeriodicTimer timer)
    {
        using (timer)
        {
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                IReceivedMessage[] snapshot;
                lock (_gate)
                {
                    if (_held.Count == 0)
                    {
                        // Decided under the lock that Add takes, so an Add that follows starts a new loop and one that preceded is seen here.
                        _loop = null;
                        return;
                    }

                    snapshot = [.. _held];
                }

                foreach (var message in snapshot)
                {
                    // A message settled while an earlier renewal ran has no lease left to extend.
                    if (IsHeld(message))
                    {
                        await RenewAsync(message).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private bool IsHeld(IReceivedMessage message)
    {
        lock (_gate)
        {
            return _held.Contains(message);
        }
    }

    // One renewal gets one interval. The renewals run one after another, so a call that hangs would otherwise keep every other held
    // message from being renewed until its lease lapsed. WaitAsync bounds a transport that ignores the token.
    private async Task RenewAsync(IReceivedMessage message)
    {
        using var timeout = new CancellationTokenSource(interval, time);
#pragma warning disable CA1031 // A failed renewal must not stop the loop or fail the batch; it is logged and the next tick tries again.
        try
        {
            await message.RenewLeaseAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                ConsumerLog.HeldLeaseRenewalFailed(logger, ex, consumer);
            }
        }
#pragma warning restore CA1031
    }
}
