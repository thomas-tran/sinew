using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using CsCheck;

namespace Sinew.Messaging.Tests.Encryption;

/// <summary>Randomised checks of the encryption invariants. Seeds are fixed so a failure reproduces.</summary>
[Trait("Category", "Property")]
public class EncryptionPropertyTests
{
    private const string Seed = "0N0XIzNsQ0O2";

    private static readonly Gen<byte[]> Bytes = Gen.Byte.Array[0, 400];
    private static readonly Gen<string> Words = Gen.String[Gen.Char.AlphaNumeric, 12, 40];

    private static readonly ContractRegistry Contracts = new ContractRegistryBuilder()
        .Add("orders.order-placed", 1, ShopJsonContext.Default.OrderPlaced, "orders", encrypt: true)
        .Add("orders.order-placed", 2, ShopJsonContext.Default.OrderPlacedV2, "orders", encrypt: true)
        .Build();

    private static MessageSerializer Serializer(params MessageKey[] keys) =>
        new(Contracts, TimeProvider.System, new MessageSerializerOptions
        {
            ServiceName = "orders",
            KeyProvider = new StaticMessageKeyProvider(keys[0], keys.Skip(1)),
        });

    [Fact]
    public void Decrypt_returns_what_Encrypt_was_given_for_any_plaintext_and_associated_data()
    {
        Gen.Select(Bytes, Bytes).Sample(
            (plaintext, aad) =>
            {
                var key = RandomNumberGenerator.GetBytes(32);

                var sealedPayload = PayloadCipher.Encrypt(key, plaintext, aad);

                Assert.True(PayloadCipher.TryDecrypt(key, sealedPayload, aad, out var result));
                Assert.Equal(plaintext, result);
                Assert.Equal(plaintext.Length + PayloadCipher.Overhead, sealedPayload.Length);
            },
            seed: Seed,
            iter: 500);
    }

    [Fact]
    public void Decrypt_refuses_any_single_bit_change_anywhere_in_the_sealed_payload()
    {
        Gen.Select(Bytes, Gen.Int[0, int.MaxValue]).Sample(
            (plaintext, position) =>
            {
                var key = RandomNumberGenerator.GetBytes(32);
                var aad = new byte[] { 1, 2, 3 };
                var sealedPayload = PayloadCipher.Encrypt(key, plaintext, aad);
                var bit = position % (sealedPayload.Length * 8);
                sealedPayload[bit / 8] ^= (byte)(1 << (bit % 8));

                Assert.False(PayloadCipher.TryDecrypt(key, sealedPayload, aad, out _));
            },
            seed: Seed,
            iter: 500);
    }

    [Fact]
    public void Decrypt_refuses_any_change_to_the_associated_data()
    {
        Gen.Select(Bytes, Gen.Int[0, int.MaxValue]).Sample(
            (aad, position) =>
            {
                if (aad.Length == 0)
                {
                    return;
                }

                var key = RandomNumberGenerator.GetBytes(32);
                var sealedPayload = PayloadCipher.Encrypt(key, [1, 2, 3], aad);
                var changed = (byte[])aad.Clone();
                changed[position % changed.Length] ^= 0x80;

                Assert.False(PayloadCipher.TryDecrypt(key, sealedPayload, changed, out _));
            },
            seed: Seed,
            iter: 500);
    }

    [Fact]
    public async Task Any_message_round_trips_and_its_text_never_appears_in_the_payload()
    {
        await Gen.Select(Gen.Guid, Words, Gen.Int[1, 1000], Words.Select(w => w.Length % 2 == 0 ? (string?)null : w)).SampleAsync(
            async (orderId, sku, quantity, tenant) =>
            {
                var serializer = Serializer(MessageKey.Generate("k1"));
                var message = new OrderPlaced(orderId, sku, quantity);

                var serialized = await serializer.SerializeAsync(message, new StageOptions { Tenant = tenant });
                var result = await serializer.DeserializeAsync(serialized.Header, serialized.Payload);

                Assert.Equal(message, result.Message);
                Assert.Equal(-1, serialized.Payload.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(sku)));
            },
            seed: Seed,
            iter: 300,
            threads: 1);
    }

    [Fact]
    public async Task A_payload_never_authenticates_under_another_id_tenant_or_contract_version()
    {
        await Gen.Select(Gen.Guid, Words, Gen.Int[0, 2]).SampleAsync(
            async (otherId, tenant, which) =>
            {
                var serializer = Serializer(MessageKey.Generate("k1"));
                var serialized = await serializer.SerializeAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), new StageOptions { Tenant = "seller-42" });
                var moved = which switch
                {
                    0 => serialized.Header with { Id = otherId.ToString("D") },
                    1 => serialized.Header with { Tenant = tenant },
                    _ => serialized.Header with { Contract = new ContractKey("orders.order-placed", 2) },
                };

                var result = await serializer.DeserializeAsync(moved, serialized.Payload);

                Assert.Equal(RejectReason.DecryptFailed, result.Reason);
            },
            seed: Seed,
            iter: 300,
            threads: 1);
    }

    [Fact]
    public async Task A_message_decrypts_exactly_when_the_receiver_holds_the_key_it_was_encrypted_with()
    {
        await Gen.Select(Gen.Int[0, 3], Gen.Int[0, 3]).SampleAsync(
            async (senderKey, receiverKeyCount) =>
            {
                var keys = Enumerable.Range(0, 4).Select(i => MessageKey.Generate("k" + i)).ToArray();
                var sender = Serializer(keys[senderKey]);
                var receiverKeys = keys.Take(receiverKeyCount + 1).ToArray();
                var receiver = Serializer(receiverKeys);
                var serialized = await sender.SerializeAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

                var result = await receiver.DeserializeAsync(serialized.Header, serialized.Payload);

                var known = senderKey <= receiverKeyCount;
                Assert.Equal(known, result.IsSuccess);
                if (!known)
                {
                    Assert.Equal(RejectReason.UnknownKey, result.Reason);
                }
            },
            seed: Seed,
            iter: 200,
            threads: 1);
    }
}
