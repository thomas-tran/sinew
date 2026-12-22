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
// [Encrypted] holds for every service that registers the type. [PersonalData] is a label that analyzer SNW0601 checks.
[Encrypted]
[Message("shipping.shipment-requested", Version = 1)]
public sealed record ShipmentRequested(
    Guid OrderId,
    [property: PersonalData] string RecipientName,
    [property: PersonalData] string AddressLine);
#endregion encrypted-contract

// Stands for a contract whose type comes from another team's package.
[Message("carrier.parcel-delivered", Version = 1)]
public sealed record ParcelDelivered(string TrackingNumber, string SignedBy);

[JsonSerializable(typeof(ShipmentRequested))]
[JsonSerializable(typeof(ParcelDelivered))]
internal sealed partial class EncryptionSamplesJson : JsonSerializerContext
{
}

/// <summary>Samples that the encryption guide page includes. They are compiled and run by <see cref="EncryptionSamplesTests"/>.</summary>
internal static class EncryptionSamples
{
    #region register-encryption
    public static IServiceCollection AddShippingMessaging(IServiceCollection services, IConfiguration configuration) =>
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();

            // CurrentKeyId and Keys:{id} are read from this section on every message, so a configuration reload rotates the key.
            messaging.UseKeyProvider(new ConfigurationMessageKeyProvider(configuration.GetSection("Sinew:Encryption")));

            // The type is marked [Encrypted], so its payload is ciphertext in the outbox, on the broker and in the inbox,
            // and a plaintext message for it is refused.
            messaging.AddContract(EncryptionSamplesJson.Default.ShipmentRequested, destination: "shipping");
        });
    #endregion register-encryption

    #region encrypt-at-registration
    // For a type you cannot mark, ask for encryption where you register it. Every service that registers it has to do the same.
    public static void AddCarrierContract(SinewMessagingBuilder messaging) =>
        messaging.AddContract(EncryptionSamplesJson.Default.ParcelDelivered, destination: "carrier", encrypt: true);
    #endregion encrypt-at-registration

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
        return serialized.Payload.Span.IndexOf(secret) < 0 && serialized.Header.Encryption is not null;
    }
    #endregion assert-no-plaintext
}
