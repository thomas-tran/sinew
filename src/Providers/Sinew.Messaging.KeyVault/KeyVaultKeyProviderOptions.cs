using System;

namespace Sinew.Messaging.KeyVault;

/// <summary>Settings of <see cref="KeyVaultMessageKeyProvider"/>.</summary>
public sealed class KeyVaultKeyProviderOptions
{
    /// <summary>The longest time an unwrapped key stays in memory.</summary>
    public static readonly TimeSpan MaxCacheLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// How long an unwrapped key is reused before Key Vault is asked again. The lifetime is absolute (it does not extend on use), so
    /// revoking the identity's unwrap permission or disabling the key takes effect within this time. Default 15 minutes; at most 24 hours.
    /// </summary>
    public TimeSpan CacheLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The most unwrapped keys held at once. Default 64, at most 4096. When full, the key cached longest ago is dropped.</summary>
    public int CacheCapacity { get; set; } = 64;

    /// <summary>How long one unwrap call may take before it fails. Default 30 seconds.</summary>
    public TimeSpan UnwrapTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The client ID of a user-assigned managed identity, or <see langword="null"/> to let <c>DefaultAzureCredential</c> choose.</summary>
    public string? ManagedIdentityClientId { get; set; }

    /// <summary>
    /// When <see langword="true"/>, the host fails to start unless the current key unwraps. Default <see langword="true"/>: a wrong key URI or a
    /// missing permission shows at deployment, not on the first message. Set it to <see langword="false"/> for a service that must start while
    /// Key Vault is unavailable; the first message then pays for the failure.
    /// </summary>
    public bool VerifyOnStartup { get; set; } = true;

    internal void Validate()
    {
        if (CacheLifetime <= TimeSpan.Zero || CacheLifetime > MaxCacheLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(CacheLifetime), CacheLifetime, "The cache lifetime is longer than zero and at most 24 hours. A short lifetime makes revocation take effect sooner; a long one saves Key Vault calls.");
        }

        if (CacheCapacity is < 1 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(CacheCapacity), CacheCapacity, "The cache capacity is between 1 and 4096 keys.");
        }

        if (UnwrapTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(UnwrapTimeout), UnwrapTimeout, "The unwrap timeout is longer than zero.");
        }
    }
}
