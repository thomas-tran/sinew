using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// Waits between attempts, in real time and not on the store's <see cref="TimeProvider"/>: what ends the wait is another process, and
/// only its requests, not this host's clock, bring that about.
/// </summary>
internal static class Backoff
{
    public static Task WaitAsync(int attempt, TimeSpan first, TimeSpan longest, CancellationToken ct)
    {
        var delay = Math.Min(first.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 16)), longest.TotalMilliseconds);
        return Task.Delay(TimeSpan.FromMilliseconds(delay * (0.5 + (Random.Shared.NextDouble() / 2))), ct);
    }
}
