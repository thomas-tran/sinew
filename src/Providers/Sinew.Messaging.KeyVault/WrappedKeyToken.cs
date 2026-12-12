using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Sinew.Messaging.KeyVault;

/// <summary>
/// The text that stands for one wrapped data key in the catalog: <c>sinew-kv1|RSA-OAEP-256|{versioned key URI}|{base64 wrapped key}</c>.
/// It records which version of the Key Vault key wrapped the data key, because only that version can unwrap it. Nothing in it is
/// secret: without permission to unwrap on the vault it is 256 bytes of ciphertext.
/// </summary>
internal sealed record WrappedKeyToken(Uri VersionedKeyId, byte[] Wrapped)
{
    public const string Algorithm = "RSA-OAEP-256";

    private const string Prefix = "sinew-kv1";
    private const int MaxLength = 4096;

    public string Format() =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}|{Algorithm}|{VersionedKeyId.AbsoluteUri}|{Convert.ToBase64String(Wrapped)}");

    /// <summary>
    /// Reads a token and checks it names a version of the configured key. A token that names another vault or another key is refused
    /// before any call is made, so a changed catalog value cannot make the provider send its Entra ID token to another host.
    /// </summary>
    public static bool TryParse(string text, Uri keyEncryptionKeyId, [NotNullWhen(true)] out WrappedKeyToken? token, out string problem)
    {
        token = null;
        problem = string.Empty;
        if (text.Length > MaxLength)
        {
            problem = "it is longer than 4096 characters";
            return false;
        }

        var parts = text.Split('|');
        if (parts.Length != 4 || parts[0] != Prefix)
        {
            problem = "it is not in the form sinew-kv1|algorithm|key URI|wrapped key; create it with CreateWrappedKeyAsync";
            return false;
        }

        if (parts[1] != Algorithm)
        {
            problem = "it names an algorithm other than RSA-OAEP-256";
            return false;
        }

        if (!Uri.TryCreate(parts[2], UriKind.Absolute, out var uri) || !IsVersionOf(uri, keyEncryptionKeyId))
        {
            problem = "it does not name a version of the configured Key Vault key";
            return false;
        }

        var wrapped = new byte[(parts[3].Length * 3 / 4) + 3];
        if (!Convert.TryFromBase64String(parts[3], wrapped, out var written) || written == 0)
        {
            problem = "the wrapped key is not valid base64";
            return false;
        }

        token = new WrappedKeyToken(uri, wrapped.AsSpan(0, written).ToArray());
        return true;
    }

    /// <summary>Whether <paramref name="candidate"/> is <c>{vault}/keys/{name}/{version}</c> for the same vault and name as the configured key.</summary>
    public static bool IsVersionOf(Uri candidate, Uri keyEncryptionKeyId)
    {
        if (candidate.Scheme != Uri.UriSchemeHttps
            || candidate.Query.Length > 0
            || candidate.Fragment.Length > 0
            || !string.Equals(candidate.Authority, keyEncryptionKeyId.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var configured = keyEncryptionKeyId.AbsolutePath.TrimEnd('/');
        var path = candidate.AbsolutePath;
        // Key Vault reports the key name as stored, which may differ in case from the configured URI.
        if (!path.StartsWith(configured + "/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var version = path[(configured.Length + 1)..];
        return version.Length > 0 && !version.Contains('/', StringComparison.Ordinal);
    }
}
