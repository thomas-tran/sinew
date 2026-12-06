using System;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.DocSamples;

#region encrypted-contract
// The record is the same whether or not it is encrypted. Encryption is chosen where the contract is registered.
[Message("shipping.shipment-requested", Version = 1)]
public sealed record ShipmentRequested(Guid OrderId, string RecipientName, string AddressLine);
#endregion encrypted-contract

[JsonSerializable(typeof(ShipmentRequested))]
internal sealed partial class EncryptionSamplesJson : JsonSerializerContext
{
}

/// <summary>Samples that the encryption guide page includes. They are compiled and run by <see cref="EncryptionSamplesTests"/>.</summary>
internal static class EncryptionSamples
{
    #region register-encryption
    // encrypt: true makes this contract's payload ciphertext in the outbox, on the broker and in the inbox.
    // The receiver refuses a plaintext message for a contract registered this way.
    public static IServiceCollection AddShippingMessaging(IServiceCollection services, IConfiguration configuration) =>
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();

            // CurrentKeyId and Keys:{id} are read from this section on every message, so a configuration reload rotates the key.
            messaging.UseKeyProvider(new ConfigurationMessageKeyProvider(configuration.GetSection("Sinew:Encryption")));

            messaging.AddContract(EncryptionSamplesJson.Default.ShipmentRequested, destination: "shipping", encrypt: true);
        });
    #endregion register-encryption

    #region rotate-keys
    // Rotation: the new key is current, the old key still decrypts what is already in the outbox and on the broker.
    // Roll this out to every consumer before producers start using the new key.
    public static IMessageKeyProvider AfterRotation(MessageKey newKey, MessageKey oldKey) =>
        new StaticMessageKeyProvider(current: newKey, retired: [oldKey]);
    #endregion rotate-keys

    #region assert-no-plaintext
    // A test that a stored row holds no plaintext: search the raw bytes, not what the library returns.
    public static async Task<bool> PayloadHoldsNoPlaintextAsync(MessageSerializer serializer, ShipmentRequested message, CancellationToken ct)
    {
        var serialized = await serializer.SerializeAsync(message, ct: ct);
        var secret = Encoding.UTF8.GetBytes(message.RecipientName);
        return serialized.Payload.AsSpan().IndexOf(secret) < 0 && serialized.Header.Encryption is not null;
    }
    #endregion assert-no-plaintext
}
