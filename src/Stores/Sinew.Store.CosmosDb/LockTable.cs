using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// Locks that make a concurrent transaction on the same key wait, which a transactional batch alone cannot do. A lock is a document; the
/// commit batch deletes it by its ETag, so a transaction whose lock was taken over cannot commit.
/// </summary>
internal sealed class LockTable(CosmosPartition partition, TimeProvider time, TimeSpan duration)
{
    // Longer than any lock is honoured, clock differences between hosts included.
    private static readonly TimeSpan CleanupMargin = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstWait = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(500);

    /// <summary>Takes the lock and returns its ETag, waiting for the holder to finish or its lock to expire.</summary>
    public async Task<string> AcquireAsync(string id, string owner, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (await TryAcquireAsync(id, owner, ct).ConfigureAwait(false) is { } etag)
            {
                return etag;
            }

            await Backoff.WaitAsync(attempt, FirstWait, LongestWait, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the lock and returns its ETag, or <see langword="null"/> while another transaction holds it.</summary>
    public async Task<string?> TryAcquireAsync(string id, string owner, CancellationToken ct)
    {
        while (true)
        {
            var mine = new LockDocument
            {
                Id = id,
                Owner = owner,
                ExpiresAt = time.GetUtcNow() + duration,
                Ttl = (int)(duration + CleanupMargin).TotalSeconds,
            };
            if (await partition.TryCreateAsync(mine, ct).ConfigureAwait(false) is { } created)
            {
                return created;
            }

            var current = await partition.ReadAsync<LockDocument>(id, ct).ConfigureAwait(false);
            if (current is null)
            {
                continue;
            }

            // The client repeats a request whose response was lost, and then finds the document its first request wrote.
            if (current.Owner == owner)
            {
                return current.ETag;
            }

            if (current.ExpiresAt > time.GetUtcNow())
            {
                return null;
            }

            if (await partition.TryReplaceAsync(mine, current.ETag!, ct).ConfigureAwait(false) is { } takenOver)
            {
                return takenOver;
            }
        }
    }

    /// <summary>Deletes the lock if <paramref name="owner"/> still holds it.</summary>
    public async Task ReleaseAsync(string id, string owner, string? etag, CancellationToken ct)
    {
        if (etag is null)
        {
            var current = await partition.ReadAsync<LockDocument>(id, ct).ConfigureAwait(false);
            if (current?.Owner != owner)
            {
                return;
            }

            etag = current.ETag!;
        }

        await partition.TryDeleteAsync(id, etag, ct).ConfigureAwait(false);
    }
}
