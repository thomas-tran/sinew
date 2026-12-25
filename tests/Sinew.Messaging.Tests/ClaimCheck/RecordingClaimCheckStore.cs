using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.ClaimChecks;

/// <summary>A claim-check store in memory that a test can fail, empty or alter.</summary>
internal sealed class RecordingClaimCheckStore : IClaimCheckStore
{
    public ConcurrentDictionary<string, byte[]> Payloads { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<int> RequestedLimits { get; } = new();

    public Exception? Failure { get; set; }

    public ValueTask PutAsync(string name, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfAsked();
        Payloads[name] = payload.ToArray();
        return default;
    }

    public ValueTask<ReadOnlyMemory<byte>?> GetAsync(string name, int maxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfAsked();
        RequestedLimits.Enqueue(maxBytes);
        return new(Payloads.TryGetValue(name, out var stored) ? stored.AsMemory(0, Math.Min(stored.Length, maxBytes)) : (ReadOnlyMemory<byte>?)null);
    }

    private void ThrowIfAsked()
    {
        if (Failure is { } failure)
        {
            throw failure;
        }
    }
}
