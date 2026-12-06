using System;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Sinew.Messaging;

/// <summary>
/// AES-256-GCM over the platform's <see cref="AesGcm"/>. Output layout: <c>nonce (12) || ciphertext || tag (16)</c>. The nonce is
/// drawn from the operating system's random source for every message; see the ADR for the collision bound and the rotation
/// limit that follows from it.
/// </summary>
internal static class PayloadCipher
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int Overhead = NonceSize + TagSize;

    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        RequireKeySize(key);

        var output = new byte[plaintext.Length + Overhead];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length), output.AsSpan(NonceSize + plaintext.Length, TagSize), associatedData);
        return output;
    }

    /// <summary>Decrypts and authenticates. Every failure (short input, wrong key, wrong associated data, altered bytes) is the same <see langword="false"/>, so a caller cannot be turned into an oracle.</summary>
    public static bool TryDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> sealedPayload, ReadOnlySpan<byte> associatedData, [NotNullWhen(true)] out byte[]? plaintext)
    {
        RequireKeySize(key);
        plaintext = null;
        if (sealedPayload.Length < Overhead)
        {
            return false;
        }

        var length = sealedPayload.Length - Overhead;
        var result = new byte[length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                sealedPayload[..NonceSize],
                sealedPayload.Slice(NonceSize, length),
                sealedPayload.Slice(NonceSize + length, TagSize),
                result,
                associatedData);
        }
        catch (CryptographicException)
        {
            // AesGcm clears the output on failure; the buffer is dropped without ever being returned.
            return false;
        }

        plaintext = result;
        return true;
    }

    private static void RequireKeySize(ReadOnlySpan<byte> key)
    {
        if (key.Length != MessageKey.SizeInBytes)
        {
            throw new ArgumentException($"The key must be {MessageKey.SizeInBytes} bytes.", nameof(key));
        }
    }
}
