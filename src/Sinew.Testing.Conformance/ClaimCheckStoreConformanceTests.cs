using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>Conformance cases for a claim-check store (<see cref="IClaimCheckStore"/>). Derive a test class and implement <see cref="CreateStoreAsync"/>.</summary>
public abstract class ClaimCheckStoreConformanceTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    /// <summary>Creates the store under test. It may be shared by the cases: each uses its own payloads.</summary>
    /// <param name="ct">Cancels creation.</param>
    /// <returns>The store.</returns>
    protected abstract ValueTask<IClaimCheckStore> CreateStoreAsync(CancellationToken ct);

    /// <summary>A stored payload reads back byte for byte, for one byte and for several megabytes.</summary>
    /// <param name="length">The payload length.</param>
    /// <returns>A task.</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(300 * 1024)]
    [InlineData(6 * 1024 * 1024)]
    public async Task ClaimCheck_stored_payload_reads_back_unchanged(int length)
    {
        using var guard = new CancellationTokenSource(Guard);
        var store = await CreateStoreAsync(guard.Token);
        var (name, payload) = Payload(length);

        await store.PutAsync(name, payload, guard.Token);
        var read = await store.GetAsync(name, length, guard.Token);

        Assert.True(read is { } bytes && bytes.Span.SequenceEqual(payload), "The payload did not read back unchanged.");
    }

    /// <summary>A second put of the same payload succeeds: a relay that retries a batch stores its payloads again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task ClaimCheck_payload_can_be_stored_again()
    {
        using var guard = new CancellationTokenSource(Guard);
        var store = await CreateStoreAsync(guard.Token);
        var (name, payload) = Payload(100);

        await store.PutAsync(name, payload, guard.Token);
        await store.PutAsync(name, payload, guard.Token);

        Assert.Equal(payload, (await store.GetAsync(name, payload.Length, guard.Token))?.ToArray());
    }

    /// <summary>Two senders can store the same payload at the same time.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task ClaimCheck_payload_can_be_stored_concurrently()
    {
        using var guard = new CancellationTokenSource(Guard);
        var store = await CreateStoreAsync(guard.Token);
        var (name, payload) = Payload(64 * 1024);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.PutAsync(name, payload, guard.Token).AsTask()));

        Assert.Equal(payload, (await store.GetAsync(name, payload.Length, guard.Token))?.ToArray());
    }

    /// <summary>A payload that was never stored is reported as absent, not as an error: the consumer refuses the message instead of retrying it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task ClaimCheck_unknown_payload_is_reported_as_absent()
    {
        using var guard = new CancellationTokenSource(Guard);
        var store = await CreateStoreAsync(guard.Token);

        Assert.Null(await store.GetAsync(Payload(100).Name, 100, guard.Token));
    }

    /// <summary>A read returns no more than the limit, so an object that grew cannot fill the receiver's memory.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task ClaimCheck_read_stops_at_the_limit()
    {
        using var guard = new CancellationTokenSource(Guard);
        var store = await CreateStoreAsync(guard.Token);
        var (name, payload) = Payload(1000);

        await store.PutAsync(name, payload, guard.Token);

        Assert.Equal(payload[..10], (await store.GetAsync(name, 10, guard.Token))?.ToArray());
    }

    /// <summary>A cancelled call throws and does not report the payload as absent.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task ClaimCheck_cancelled_read_throws()
    {
        var store = await CreateStoreAsync(CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetAsync(Payload(100).Name, 100, cancelled.Token).AsTask());
    }

    private static (string Name, byte[] Payload) Payload(int length)
    {
        // The first 16 bytes are unique, so cases that share a container do not see each other's payloads.
        var payload = new byte[length];
        RandomNumberGenerator.Fill(payload);
        return (Convert.ToHexStringLower(SHA256.HashData(length >= 16 ? payload : [.. payload, .. Guid.NewGuid().ToByteArray()])), payload);
    }
}
