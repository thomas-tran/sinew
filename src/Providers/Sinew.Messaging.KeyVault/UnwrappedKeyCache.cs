using System;
using System.Collections.Generic;
using System.Threading;

namespace Sinew.Messaging.KeyVault;

/// <summary>
/// Holds unwrapped keys for a fixed time and at most a fixed number. The lifetime is absolute, so a key whose permission was
/// revoked in Key Vault stops being served within the lifetime. A lock guards the dictionary; every operation is a few dictionary
/// steps, and eviction scans at most <c>capacity</c> entries only when the cache is full.
/// </summary>
internal sealed class UnwrappedKeyCache(int capacity, TimeSpan lifetime, TimeProvider time)
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Returns the key when it is fresh and was unwrapped from this exact catalog value.</summary>
    public MessageKey? TryGet(string keyId, string token)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(keyId, out var entry))
            {
                return null;
            }

            if (entry.ExpiresAt <= time.GetUtcNow() || !string.Equals(entry.Token, token, StringComparison.Ordinal))
            {
                _entries.Remove(keyId);
                return null;
            }

            return entry.Key;
        }
    }

    public void Remove(string keyId)
    {
        lock (_gate)
        {
            _entries.Remove(keyId);
        }
    }

    public void Add(string keyId, string token, MessageKey key)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (!_entries.ContainsKey(keyId) && _entries.Count >= capacity)
            {
                Evict(now);
            }

            _entries[keyId] = new Entry(key, token, now + lifetime);
        }
    }

    private void Evict(DateTimeOffset now)
    {
        string? oldest = null;
        var oldestExpiry = DateTimeOffset.MaxValue;
        List<string>? expired = null;
        foreach (var (id, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                (expired ??= []).Add(id);
            }
            else if (entry.ExpiresAt < oldestExpiry)
            {
                oldest = id;
                oldestExpiry = entry.ExpiresAt;
            }
        }

        if (expired is not null)
        {
            foreach (var id in expired)
            {
                _entries.Remove(id);
            }
        }

        if (_entries.Count >= capacity && oldest is not null)
        {
            _entries.Remove(oldest);
        }
    }

    private readonly record struct Entry(MessageKey Key, string Token, DateTimeOffset ExpiresAt);
}
