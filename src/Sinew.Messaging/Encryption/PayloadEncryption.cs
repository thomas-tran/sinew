namespace Sinew.Messaging;

/// <summary>
/// How a payload was encrypted, carried in the envelope so a receiver can pick the key and the scheme without reading the
/// payload. None of these values is secret.
/// </summary>
/// <param name="KeyId">Names the key in the receiver's <see cref="IMessageKeyProvider"/>. Letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, up to 64 characters.</param>
/// <param name="Algorithm">The cipher. <see cref="AesGcm256"/> is the only value this build writes and reads.</param>
/// <param name="Version">The scheme version: how the payload bytes and the associated data are laid out. <see cref="CurrentVersion"/> is the only value this build reads.</param>
public sealed record PayloadEncryption(string KeyId, string Algorithm, int Version)
{
    /// <summary>AES with a 256-bit key in Galois/Counter Mode (the JOSE name <c>A256GCM</c>), a 96-bit nonce and a 128-bit tag.</summary>
    public const string AesGcm256 = "A256GCM";

    /// <summary>
    /// Scheme version 1: the payload is <c>nonce (12 bytes) || ciphertext || tag (16 bytes)</c> and the associated data binds key
    /// id, algorithm, scheme version, message ID, contract name and version, and tenant.
    /// </summary>
    public const int CurrentVersion = 1;
}
