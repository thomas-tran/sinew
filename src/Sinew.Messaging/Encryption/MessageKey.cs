using System;
using System.Buffers;
using System.Security.Cryptography;

namespace Sinew.Messaging;

/// <summary>
/// A 256-bit data-encryption key and its ID. The ID travels in every encrypted envelope; the key never leaves the process that
/// resolved it. The type has no members that print or serialize the key.
/// </summary>
public sealed class MessageKey
{
    /// <summary>The key length in bytes (AES-256).</summary>
    public const int SizeInBytes = 32;

    /// <summary>The longest key ID.</summary>
    public const int MaxIdLength = 64;

    // The ID is copied from a header on receive and handed to a provider, so it is restricted to characters that are safe in a
    // log line, a URL path segment and a configuration key.
    private static readonly SearchValues<char> IdCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-");

    private readonly byte[] _material;

    /// <summary>Creates a key. The material is copied, so the caller can clear its buffer.</summary>
    /// <param name="id">The key ID, see <see cref="IsValidId"/>.</param>
    /// <param name="material">Exactly <see cref="SizeInBytes"/> bytes.</param>
    /// <exception cref="ArgumentException">The ID or the length of the material is invalid. The message never contains the material.</exception>
    public MessageKey(string id, ReadOnlySpan<byte> material)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException(
                $"A key ID is 1 to {MaxIdLength} characters from A-Z, a-z, 0-9, '.', '_' and '-'. Choose an ID such as 'orders-2026-12'.", nameof(id));
        }

        if (material.Length != SizeInBytes)
        {
            throw new ArgumentException(
                $"A message key is {SizeInBytes} bytes (256 bits); the material given is {material.Length} bytes. Generate it with a cryptographic random source.", nameof(material));
        }

        Id = id;
        _material = material.ToArray();
    }

    /// <summary>The key ID.</summary>
    public string Id { get; }

    internal ReadOnlyMemory<byte> Material => _material;

    /// <summary>Whether a string is a valid key ID.</summary>
    /// <param name="id">The candidate.</param>
    /// <returns><see langword="true"/> when it is 1 to <see cref="MaxIdLength"/> characters from A-Z, a-z, 0-9, <c>.</c>, <c>_</c> and <c>-</c>.</returns>
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id.AsSpan().IndexOfAnyExcept(IdCharacters) < 0;

    /// <summary>Creates a key from the platform's cryptographic random source. For tests and development; production keys come from your key custody.</summary>
    /// <param name="id">The key ID.</param>
    /// <returns>A new random key.</returns>
    public static MessageKey Generate(string id)
    {
        Span<byte> material = stackalloc byte[SizeInBytes];
        RandomNumberGenerator.Fill(material);
        var key = new MessageKey(id, material);
        CryptographicOperations.ZeroMemory(material);
        return key;
    }

    /// <summary>The ID only. The key is never printed.</summary>
    /// <returns>A description that names the ID.</returns>
    public override string ToString() => $"MessageKey({Id})";
}
