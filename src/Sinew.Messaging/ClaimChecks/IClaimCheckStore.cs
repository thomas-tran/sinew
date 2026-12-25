using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Holds payloads that are too large for the broker. The sender puts the payload here and sends a reference, and the receiver fetches
/// it before the message is read. Sinew never deletes a payload: a message can be delivered again, read by several subscriptions, or
/// replayed from the quarantine long after it was sent. Expire payloads with a rule of the storage service that outlasts all of these.
/// </summary>
public interface IClaimCheckStore
{
    /// <summary>
    /// Stores a payload. The name is derived from the bytes, so a second call with the same name carries the same bytes: it must succeed,
    /// and must restart the age that an expiry rule looks at.
    /// </summary>
    /// <param name="name">64 lowercase hexadecimal digits, safe as a file or object name.</param>
    /// <param name="payload">The payload. Ciphertext when the contract is encrypted, otherwise the message in clear.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the payload is durable.</returns>
    ValueTask PutAsync(string name, ReadOnlyMemory<byte> payload, CancellationToken ct);

    /// <summary>
    /// Reads a payload. Throw when the store cannot answer (an outage, a missing container, no permission): the message is then retried.
    /// </summary>
    /// <param name="name">The name given to <see cref="PutAsync"/>.</param>
    /// <param name="maxBytes">The most bytes to read. Stop there when the stored object is larger; the caller verifies what it gets.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The bytes, or <see langword="null"/> when the store answered that it has no such payload.</returns>
    ValueTask<ReadOnlyMemory<byte>?> GetAsync(string name, int maxBytes, CancellationToken ct);
}
