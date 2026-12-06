using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// A fixed set of keys held in memory: one current key for new messages and any number of retired keys that still decrypt.
/// For tests and local development, and for a service whose keys are loaded once at startup from a source you control. It does
/// not reload, so rotating means starting a new process with a new set.
/// </summary>
public sealed class StaticMessageKeyProvider : IMessageKeyProvider
{
    private readonly Dictionary<string, MessageKey> _keys = new(StringComparer.Ordinal);
    private readonly string _currentId;

    /// <summary>Creates a provider.</summary>
    /// <param name="current">The key new messages are encrypted with.</param>
    /// <param name="retired">Older keys that still decrypt received messages.</param>
    /// <exception cref="ArgumentException">Two keys have the same ID.</exception>
    public StaticMessageKeyProvider(MessageKey current, IEnumerable<MessageKey>? retired = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        Add(current);
        if (retired is not null)
        {
            foreach (var key in retired)
            {
                ArgumentNullException.ThrowIfNull(key);
                Add(key);
            }
        }

        _currentId = current.Id;
    }

    /// <inheritdoc />
    public ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ValueTask<string>(_currentId);
    }

    /// <inheritdoc />
    public ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ValueTask<MessageKey?>(_keys.GetValueOrDefault(keyId));
    }

    private void Add(MessageKey key)
    {
        if (!_keys.TryAdd(key.Id, key))
        {
            throw new ArgumentException($"Two keys have the ID '{key.Id}'. Key IDs identify one key each.");
        }
    }
}
