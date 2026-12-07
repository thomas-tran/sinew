using System;

namespace Sinew.Messaging;

/// <summary>Exponential backoff with equal jitter: the delay is spread evenly between half and all of the exponential value.</summary>
/// <remarks>Internal because only <see cref="OutboxRelay"/> uses it; the public knobs are the relay's backoff options.</remarks>
internal sealed class BackoffPolicy
{
    private readonly TimeSpan _initial;
    private readonly TimeSpan _max;
    private readonly Func<double> _jitter;

    /// <summary>Creates a policy.</summary>
    /// <param name="initial">The delay after the first failure.</param>
    /// <param name="max">The longest delay.</param>
    /// <param name="jitter">Returns a value from 0 to 1. Defaults to a random value.</param>
    public BackoffPolicy(TimeSpan initial, TimeSpan max, Func<double>? jitter = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initial, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, initial);
        _initial = initial;
        _max = max;
        _jitter = jitter ?? Random.Shared.NextDouble;
    }

    /// <summary>The delay before the next attempt.</summary>
    /// <param name="failures">The number of consecutive failures so far, at least one.</param>
    /// <returns>The delay.</returns>
    public TimeSpan DelayAfter(int failures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);
        var exponent = Math.Min(failures - 1, 30);
        var ticks = Math.Min(_initial.Ticks * (double)(1L << exponent), _max.Ticks);
        var spread = Math.Clamp(_jitter(), 0.0, 1.0);
        return TimeSpan.FromTicks((long)(ticks * (0.5 + (0.5 * spread))));
    }
}
