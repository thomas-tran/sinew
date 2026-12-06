using System;
using System.Diagnostics.Metrics;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.KeyVault;

/// <summary>Registers the Azure Key Vault key provider with the messaging builder.</summary>
public static class KeyVaultRegistration
{
    /// <summary>
    /// Takes message-encryption keys from wrapped values in configuration, unwrapped by an Azure Key Vault key. The service authenticates
    /// with <c>DefaultAzureCredential</c> (managed identity in Azure); no secret is accepted. The identity needs the <c>unwrapKey</c>
    /// permission on the key, and <c>wrapKey</c> only where <see cref="KeyVaultMessageKeyProvider.CreateWrappedKeyAsync"/> runs.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="keyEncryptionKeyId">The Key Vault key without a version, <c>https://{vault}.vault.azure.net/keys/{name}</c>. Versions are read from each wrapped key, so rotating the key needs no change here.</param>
    /// <param name="wrappedKeys">The section holding <c>CurrentKeyId</c> and <c>Keys:{id}</c>, for example <c>configuration.GetSection("Sinew:Encryption")</c>. It is read on every message, so a reload rotates without a restart.</param>
    /// <param name="configure">Changes the provider options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="keyEncryptionKeyId"/> is not an https Key Vault key URI without a version.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its bounds.</exception>
    /// <exception cref="InvalidOperationException">A key provider was already set.</exception>
    public static SinewMessagingBuilder UseKeyVaultKeyProvider(
        this SinewMessagingBuilder builder, Uri keyEncryptionKeyId, IConfiguration wrappedKeys, Action<KeyVaultKeyProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(keyEncryptionKeyId);
        ArgumentNullException.ThrowIfNull(wrappedKeys);
        KeyVaultMessageKeyProvider.ValidateKeyEncryptionKeyId(keyEncryptionKeyId);
        var options = new KeyVaultKeyProviderOptions();
        configure?.Invoke(options);
        options.Validate();
        if (builder.Services.Any(d => d.ServiceType == typeof(IMessageKeyProvider)))
        {
            throw new InvalidOperationException("A key provider was already set. A service has one source of message keys.");
        }

        builder.Services.AddSingleton(sp => new KeyVaultMessageKeyProvider(
            keyEncryptionKeyId,
            wrappedKeys,
            options,
            sp.GetService<TimeProvider>(),
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILogger<KeyVaultMessageKeyProvider>>()));
        builder.Services.AddSingleton<IMessageKeyProvider>(static sp => sp.GetRequiredService<KeyVaultMessageKeyProvider>());
        if (options.VerifyOnStartup)
        {
            builder.Services.AddSingleton<IHostedService>(static sp => new KeyVaultStartupCheck(sp.GetRequiredService<KeyVaultMessageKeyProvider>()));
        }

        return builder;
    }
}
