using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Sinew.Messaging.KeyVault.Tests;

/// <summary>
/// A stand-in for one Key Vault key with versions. It is not Key Vault: wrapping is AES-GCM under a per-version secret, so a
/// wrapped key is only readable by asking this object for the version that wrapped it, the property the provider depends on. A
/// version-less client uses the newest version, as the service does. Errors use the status codes the service returns.
/// </summary>
internal sealed class FakeVault
{
    public static readonly Uri KekUri = new("https://shop-kv.vault.azure.net/keys/orders-messages");

    private readonly Dictionary<string, byte[]> _versions = [];
    private readonly HashSet<string> _disabled = [];
    private string _latest = string.Empty;

    public FakeVault() => RotateKey();

    public Exception? Outage { get; set; }

    /// <summary>When set, a wrap or unwrap waits for it, so a test can hold calls open.</summary>
    public Task? Gate { get; set; }

    /// <summary>When set, a wrap reports the key without a version, as a misbehaving service or proxy might.</summary>
    public bool OmitVersionInWrapResult { get; set; }

    public int WrapCalls { get; private set; }

    public int UnwrapCalls { get; private set; }

    public List<Uri> ClientRequests { get; } = [];

    public List<string> UnwrapVersions { get; } = [];

    /// <summary>The plaintext of the last key wrapped, so a test can tell what the provider produced.</summary>
    public byte[] LastPlaintext { get; private set; } = [];

    public string LatestVersion => _latest;

    public Func<Uri, CryptographyClient> Factory => uri =>
    {
        lock (ClientRequests)
        {
            ClientRequests.Add(uri);
        }

        return new FakeClient(this, uri);
    };

    public int ClientsFor(Uri uri)
    {
        lock (ClientRequests)
        {
            return ClientRequests.Count(requested => requested == uri);
        }
    }

    public string RotateKey()
    {
        _latest = Guid.NewGuid().ToString("N");
        _versions[_latest] = RandomNumberGenerator.GetBytes(32);
        return _latest;
    }

    public void Disable(string version) => _disabled.Add(version);

    public static Uri Versioned(string version) => new($"{KekUri}/{version}");

    /// <summary>Wraps bytes of any length, for a test that needs a wrapped value that is not a 256-bit key.</summary>
    public byte[] WrapRaw(string version, byte[] plaintext) => Seal(_versions[version], plaintext);

    private static byte[] Seal(byte[] secret, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(secret, 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return [.. nonce, .. cipher, .. tag];
    }

    private async Task<WrapResult> WrapAsync(string? pinned, KeyWrapAlgorithm algorithm, byte[] key, CancellationToken ct)
    {
        WrapCalls++;
        await EnterAsync(ct);
        var version = pinned ?? _latest;
        RequireUsable(version);
        LastPlaintext = (byte[])key.Clone();
        return CryptographyModelFactory.WrapResult(OmitVersionInWrapResult ? KekUri.ToString() : $"{KekUri}/{version}", Seal(_versions[version], key), algorithm);
    }

    private async Task<UnwrapResult> UnwrapAsync(string? pinned, KeyWrapAlgorithm algorithm, byte[] wrapped, CancellationToken ct)
    {
        UnwrapCalls++;
        await EnterAsync(ct);
        var version = pinned ?? _latest;
        UnwrapVersions.Add(version);
        RequireUsable(version);
        if (algorithm != KeyWrapAlgorithm.RsaOaep256)
        {
            throw new RequestFailedException(400, "The algorithm is not valid for this key.");
        }

        try
        {
            using var aes = new AesGcm(_versions[version], 16);
            var plain = new byte[wrapped.Length - 28];
            aes.Decrypt(wrapped.AsSpan(0, 12), wrapped.AsSpan(12, plain.Length), wrapped.AsSpan(wrapped.Length - 16), plain);
            return CryptographyModelFactory.UnwrapResult($"{KekUri}/{version}", plain, algorithm);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new RequestFailedException(400, "The ciphertext is not valid for this key.");
        }
    }

    private async Task EnterAsync(CancellationToken ct)
    {
        if (Outage is not null)
        {
            throw Outage;
        }

        if (Gate is not null)
        {
            await Gate.WaitAsync(ct);
        }
    }

    private void RequireUsable(string version)
    {
        if (!_versions.ContainsKey(version))
        {
            throw new RequestFailedException(404, "Key not found.");
        }

        if (_disabled.Contains(version))
        {
            throw new RequestFailedException(403, "Operation is not permitted on a disabled key.");
        }
    }

    private sealed class FakeClient : CryptographyClient
    {
        private readonly FakeVault _vault;
        private readonly string? _pinned;

        public FakeClient(FakeVault vault, Uri keyId)
        {
            _vault = vault;
            _pinned = keyId.Segments.Length > 3 ? keyId.Segments[^1].TrimEnd('/') : null;
        }

        public override Task<WrapResult> WrapKeyAsync(KeyWrapAlgorithm algorithm, byte[] key, CancellationToken cancellationToken = default) =>
            _vault.WrapAsync(_pinned, algorithm, key, cancellationToken);

        public override Task<UnwrapResult> UnwrapKeyAsync(KeyWrapAlgorithm algorithm, byte[] encryptedKey, CancellationToken cancellationToken = default) =>
            _vault.UnwrapAsync(_pinned, algorithm, encryptedKey, cancellationToken);
    }
}
