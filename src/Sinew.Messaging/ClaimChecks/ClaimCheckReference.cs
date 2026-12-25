using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;

namespace Sinew.Messaging;

/// <summary>
/// The header that stands in for a stored payload: its SHA-256 and its length. It never says where the store is, so a message cannot
/// make a receiver call an address of the sender's choice.
/// </summary>
internal sealed record ClaimCheckReference(string Name, int Length)
{
    public const string Header = "sinew-claimcheck";

    private const string Algorithm = "sha256:";
    private const int NameLength = SHA256.HashSizeInBytes * 2;

    public static ClaimCheckReference To(ReadOnlyMemory<byte> payload) => new(NameOf(payload), payload.Length);

    public static bool IsIn(IReadOnlyDictionary<string, string> headers) => headers.ContainsKey(Header);

    public bool Matches(ReadOnlyMemory<byte> payload) => payload.Length == Length && string.Equals(NameOf(payload), Name, StringComparison.Ordinal);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Algorithm}{Name};{Length}");

    public static bool TryParse(string text, [NotNullWhen(true)] out ClaimCheckReference? reference)
    {
        reference = null;
        var separator = Algorithm.Length + NameLength;
        if (text.Length <= separator || text[separator] != ';' || !text.StartsWith(Algorithm, StringComparison.Ordinal))
        {
            return false;
        }

        var name = text[Algorithm.Length..separator];
        if (!name.All(char.IsAsciiHexDigitLower)
            || !int.TryParse(text.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || length == 0)
        {
            return false;
        }

        reference = new ClaimCheckReference(name, length);
        return true;
    }

    private static string NameOf(ReadOnlyMemory<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload.Span));
}
