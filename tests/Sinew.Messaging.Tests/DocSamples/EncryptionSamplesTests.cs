using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.DocSamples;

public class EncryptionSamplesTests
{
    private static IConfiguration Config(string keyId, byte[] material) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sinew:Encryption:CurrentKeyId"] = keyId,
            ["Sinew:Encryption:Keys:" + keyId] = Convert.ToBase64String(material),
        })
        .Build();

    [Fact]
    public async Task The_registered_sample_encrypts_the_payload_and_the_receiver_reads_it_back()
    {
        var services = new ServiceCollection();
        EncryptionSamples.AddShippingMessaging(services, Config("2026-12", RandomNumberGenerator.GetBytes(32)));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var serializer = provider.GetRequiredService<MessageSerializer>();
        var message = new ShipmentRequested(Guid.NewGuid(), "Alex Example", "1 Sample Street");

        var holdsNoPlaintext = await EncryptionSamples.PayloadHoldsNoPlaintextAsync(serializer, message, TestContext.Current.CancellationToken);
        var serialized = await serializer.SerializeAsync(message, ct: TestContext.Current.CancellationToken);
        var received = await serializer.DeserializeAsync(serialized.Header, serialized.Payload, TestContext.Current.CancellationToken);

        Assert.True(holdsNoPlaintext);
        Assert.Equal("2026-12", serialized.Header.Encryption!.KeyId);
        Assert.Equal(message, received.Message);
    }

    [Fact]
    public async Task The_sample_that_encrypts_at_registration_encrypts_a_type_without_the_attribute()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseKeyProvider(new StaticMessageKeyProvider(MessageKey.Generate("2026-12")));
            EncryptionSamples.AddCarrierContract(messaging);
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var serialized = await provider.GetRequiredService<MessageSerializer>()
            .SerializeAsync(new ParcelDelivered("TRACK-1", "Alex Example"), ct: TestContext.Current.CancellationToken);

        Assert.Equal("2026-12", serialized.Header.Encryption?.KeyId);
    }

    [Fact]
    public async Task The_rotation_sample_reads_messages_encrypted_under_the_old_key_and_writes_under_the_new_one()
    {
        var oldKey = MessageKey.Generate("2026-06");
        var newKey = MessageKey.Generate("2026-12");
        var contracts = new ContractRegistryBuilder()
            .Add("shipping.shipment-requested", 1, EncryptionSamplesJson.Default.ShipmentRequested, "shipping")
            .Build();
        MessageSerializer Create(IMessageKeyProvider keys) =>
            new(contracts, TimeProvider.System, new MessageSerializerOptions { ServiceName = "shipping", KeyProvider = keys });
        var message = new ShipmentRequested(Guid.NewGuid(), "Alex Example", "1 Sample Street");
        var before = await Create(new StaticMessageKeyProvider(oldKey)).SerializeAsync(message, ct: TestContext.Current.CancellationToken);

        var rotated = Create(EncryptionSamples.AfterRotation(newKey, oldKey));
        var after = await rotated.SerializeAsync(message, ct: TestContext.Current.CancellationToken);

        Assert.Equal(message, (await rotated.DeserializeAsync(before.Header, before.Payload, TestContext.Current.CancellationToken)).Message);
        Assert.Equal("2026-12", after.Header.Encryption!.KeyId);
    }
}
