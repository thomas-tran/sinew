using System;
using System.IO.Hashing;

namespace Sinew.Messaging;

/// <summary>
/// The payload hash used to tell a duplicate delivery from a message ID reused with different content. It is
/// non-cryptographic on purpose: an ID collision here is a producer bug, not an attack, and the hash runs at memory bandwidth.
/// </summary>
public static class PayloadHash
{
    /// <summary>The hash length in bytes.</summary>
    public const int Length = 16;

    /// <summary>Computes XxHash128 over the stored payload bytes.</summary>
    /// <param name="payload">The payload exactly as stored and sent.</param>
    /// <returns>16 bytes.</returns>
    public static byte[] Compute(ReadOnlySpan<byte> payload) => XxHash128.Hash(payload);
}
