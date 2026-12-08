using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.KeyVault.Tests.DocSamples;

#region key-vault-contract
// The contract is declared as for any encrypted message; Key Vault only changes where the keys come from.
[Message("shipping.shipment-requested", Version = 1)]
public sealed record ShipmentRequested(Guid OrderId, string RecipientName, string AddressLine);
#endregion key-vault-contract

[JsonSerializable(typeof(ShipmentRequested))]
internal sealed partial class KeyVaultSamplesJson : JsonSerializerContext
{
}

/// <summary>Samples that the Key Vault guide page includes. They are compiled and run by <see cref="KeyVaultSamplesTests"/>.</summary>
internal static class KeyVaultSamples
{
    #region register-key-vault
    // The key is named without a version: each wrapped key records the version that wrapped it, so rotating the key needs no change here.
    // The service signs in with DefaultAzureCredential (managed identity in Azure); no secret is configured anywhere.
    public static IServiceCollection AddShippingMessaging(IServiceCollection services, IConfiguration configuration) =>
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();

            messaging.UseKeyVaultKeyProvider(
                new Uri("https://shop-kv.vault.azure.net/keys/shipping-messages"),
                configuration.GetSection("Sinew:Encryption"),
                options =>
                {
                    options.CacheLifetime = TimeSpan.FromMinutes(10);
                    // VerifyOnStartup is on by default; set it to false only if the service must start while Key Vault is unavailable.
                });

            messaging.AddContract(KeyVaultSamplesJson.Default.ShipmentRequested, destination: "shipping", encrypt: true);
        });
    #endregion register-key-vault

    #region create-wrapped-key
    // Run from a deployment step or an operator tool, with an identity that may wrap with the key.
    // The result is ciphertext only Key Vault can open: store it under Keys:{id} and set CurrentKeyId to start using it.
    public static ValueTask<string> CreateNextKeyAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<KeyVaultMessageKeyProvider>().CreateWrappedKeyAsync(ct);
    #endregion create-wrapped-key

    #region check-key-vault
    // For a health check or a deployment gate: succeeds only if the current key exists, Key Vault answers and the identity may unwrap it.
    public static ValueTask CheckCurrentKeyAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<KeyVaultMessageKeyProvider>().CheckAsync(ct);
    #endregion check-key-vault
}
