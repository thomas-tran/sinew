using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.Encryption;

/// <summary>Counts and records provider calls, and can be told to fail.</summary>
internal sealed class RecordingKeyProvider(IMessageKeyProvider inner) : IMessageKeyProvider
{
    public int CurrentCalls { get; private set; }

    public int KeyCalls { get; private set; }

    public string? LastTenant { get; private set; }

    public Exception? Failure { get; set; }

    public async ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct)
    {
        CurrentCalls++;
        LastTenant = tenant;
        if (Failure is not null)
        {
            throw Failure;
        }

        return await inner.GetCurrentKeyIdAsync(contract, tenant, ct);
    }

    public async ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct)
    {
        KeyCalls++;
        if (Failure is not null)
        {
            throw Failure;
        }

        return await inner.GetKeyAsync(keyId, ct);
    }
}

public class EncryptedSerializerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(Start);
    private readonly MessageKey _k1 = MessageKey.Generate("k1");
    private readonly MessageKey _k2 = MessageKey.Generate("k2");

    private static ContractRegistry Registry(bool encryptOrders = true) => new ContractRegistryBuilder()
        .Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, destination: "orders",
            orderingKey: m => m.OrderId.ToString(), encrypt: encryptOrders)
        .Add(Contracts.ReserveStockName, 1, ShopJsonContext.Default.ReserveStock, destination: "inventory")
        .Build();

    private MessageSerializer Create(IMessageKeyProvider? keys, ContractRegistry? contracts = null, int maxPayload = 1024 * 1024) =>
        new(contracts ?? Registry(), _time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = keys, MaxPayloadBytes = maxPayload });

    private MessageSerializer CreateWith(MessageKey current, params MessageKey[] retired) =>
        Create(new StaticMessageKeyProvider(current, retired));

    private static OrderPlaced Order() => new(Samples.OrderId, "SKU-SECRET-1", 2);

    [Fact]
    public async Task SerializeAsync_encrypts_the_payload_and_records_the_key_in_the_envelope()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        Assert.Equal(new PayloadEncryption("k1", PayloadEncryption.AesGcm256, 2), message.Header.Encryption);
        Assert.Equal(-1, message.Payload.Span.IndexOf("SKU-SECRET-1"u8));
        Assert.Equal(-1, message.Payload.Span.IndexOf("orderId"u8));
    }

    [Fact]
    public async Task SerializeAsync_adds_28_bytes_to_the_encoded_payload()
    {
        var plain = await Create(null, Registry(encryptOrders: false)).SerializeAsync(Order(), ct: Ct);
        var sealedMessage = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        Assert.Equal(plain.Payload.Length + 28, sealedMessage.Payload.Length);
    }

    [Fact]
    public async Task SerializeAsync_hashes_the_ciphertext_not_the_plaintext()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);
        var plain = await Create(null, Registry(encryptOrders: false)).SerializeAsync(Order(), ct: Ct);

        Assert.Equal(PayloadHash.Compute(message.Payload.Span), message.PayloadHash);
        Assert.NotEqual(PayloadHash.Compute(plain.Payload.Span), message.PayloadHash);
    }

    [Fact]
    public async Task SerializeAsync_of_the_same_message_twice_gives_different_ciphertext_and_hash()
    {
        var serializer = CreateWith(_k1);
        var options = new StageOptions { MessageId = Guid.NewGuid().ToString("D") };

        var first = await serializer.SerializeAsync(Order(), options, Ct);
        var second = await serializer.SerializeAsync(Order(), options, Ct);

        Assert.NotEqual(first.Payload, second.Payload);
        Assert.NotEqual(first.PayloadHash, second.PayloadHash);
    }

    [Fact]
    public async Task SerializeAsync_leaves_contracts_that_are_not_marked_encrypted_in_plaintext_even_when_a_provider_is_configured()
    {
        var message = await CreateWith(_k1).SerializeAsync(new ReserveStock(Samples.OrderId, "SKU-1", 1), ct: Ct);

        Assert.Null(message.Header.Encryption);
        Assert.NotEqual(-1, message.Payload.Span.IndexOf("SKU-1"u8));
    }

    [Fact]
    public async Task SerializeAsync_asks_the_provider_for_the_current_key_of_the_message_tenant()
    {
        var provider = new RecordingKeyProvider(new StaticMessageKeyProvider(_k1));

        await Create(provider).SerializeAsync(Order(), new StageOptions { Tenant = "seller-42" }, Ct);

        Assert.Equal("seller-42", provider.LastTenant);
    }

    [Fact]
    public void Serialize_of_an_encrypted_contract_throws_and_points_to_SerializeAsync()
    {
        var serializer = CreateWith(_k1);

        var ex = Assert.Throws<InvalidOperationException>(() => serializer.Serialize(Order()));

        Assert.Contains("SerializeAsync", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_of_a_plaintext_contract_still_works_without_a_provider()
    {
        var message = Create(null, Registry(encryptOrders: false)).Serialize(new ReserveStock(Samples.OrderId, "SKU-1", 1));

        Assert.Null(message.Header.Encryption);
    }

    [Fact]
    public void Constructor_when_a_contract_is_encrypted_and_there_is_no_provider_throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Create(null));

        Assert.Contains("key provider", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Contracts.OrderPlacedName, ex.Message, StringComparison.Ordinal);
    }

    private sealed class MissingKeyProvider : IMessageKeyProvider
    {
        public ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct) => new("ghost");

        public ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct) => new((MessageKey?)null);
    }

    [Fact]
    public async Task SerializeAsync_when_the_provider_has_no_key_for_its_own_current_id_throws()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Create(new MissingKeyProvider()).SerializeAsync(Order(), ct: Ct));

        Assert.Contains("ghost", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SerializeAsync_when_the_provider_fails_the_failure_propagates()
    {
        var provider = new RecordingKeyProvider(new StaticMessageKeyProvider(_k1)) { Failure = new TimeoutException("vault down") };

        await Assert.ThrowsAsync<TimeoutException>(async () => await Create(provider).SerializeAsync(Order(), ct: Ct));
    }

    private static async Task<DeserializeResult> ReceiveAsync(MessageSerializer serializer, SerializedMessage message) =>
        await serializer.DeserializeAsync(message.Header, message.Payload, Ct);

    [Fact]
    public async Task DeserializeAsync_round_trips_an_encrypted_message()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), new StageOptions { Tenant = "seller-42" }, Ct);

        var result = await ReceiveAsync(serializer, message);

        Assert.True(result.IsSuccess, result.Detail);
        Assert.Equal(Order(), result.Message);
    }

    [Fact]
    public async Task DeserializeAsync_decodes_plaintext_messages_of_plaintext_contracts_unchanged()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(new ReserveStock(Samples.OrderId, "SKU-1", 1), ct: Ct);

        var result = await ReceiveAsync(serializer, message);

        Assert.Equal(new ReserveStock(Samples.OrderId, "SKU-1", 1), result.Message);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_ciphertext_is_altered_in_any_region_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        foreach (var index in new[] { 0, 5, 11, 12, message.Payload.Length - 17, message.Payload.Length - 16, message.Payload.Length - 1 })
        {
            var altered = message.Payload.ToArray();
            altered[index] ^= 0x01;

            var result = await serializer.DeserializeAsync(message.Header, altered, Ct);

            Assert.Equal(RejectReason.DecryptFailed, result.Reason);
        }
    }

    [Fact]
    public async Task DeserializeAsync_when_the_payload_is_shorter_than_nonce_and_tag_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        var result = await serializer.DeserializeAsync(message.Header, message.Payload[..20], Ct);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_key_id_in_the_envelope_is_changed_to_another_known_key_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1, _k2);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);
        var header = message.Header with { Encryption = message.Header.Encryption! with { KeyId = "k2" } };

        var result = await serializer.DeserializeAsync(header, message.Payload, Ct);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_envelope_names_an_unsupported_algorithm_or_scheme_rejects_with_InvalidEnvelope()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        var algorithm = message.Header with { Encryption = message.Header.Encryption! with { Algorithm = "ROT13" } };
        var scheme = message.Header with { Encryption = message.Header.Encryption! with { Version = 9 } };

        Assert.Equal(RejectReason.InvalidEnvelope, (await serializer.DeserializeAsync(algorithm, message.Payload, Ct)).Reason);
        Assert.Equal(RejectReason.InvalidEnvelope, (await serializer.DeserializeAsync(scheme, message.Payload, Ct)).Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_a_ciphertext_is_moved_under_another_message_id_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var victim = await serializer.SerializeAsync(Order(), ct: Ct);
        var other = await serializer.SerializeAsync(Order(), ct: Ct);

        var result = await serializer.DeserializeAsync(other.Header, victim.Payload, Ct);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_tenant_is_changed_or_removed_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), new StageOptions { Tenant = "seller-42" }, Ct);

        var otherTenant = await serializer.DeserializeAsync(message.Header with { Tenant = "seller-7" }, message.Payload, Ct);
        var noTenant = await serializer.DeserializeAsync(message.Header with { Tenant = null }, message.Payload, Ct);

        Assert.Equal(RejectReason.DecryptFailed, otherTenant.Reason);
        Assert.Equal(RejectReason.DecryptFailed, noTenant.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_expiry_is_changed_or_removed_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), new StageOptions { ExpiresIn = TimeSpan.FromMinutes(1) }, Ct);

        var later = await serializer.DeserializeAsync(message.Header with { ExpiresAt = message.Header.ExpiresAt!.Value.AddDays(1) }, message.Payload, Ct);
        var removed = await serializer.DeserializeAsync(message.Header with { ExpiresAt = null }, message.Payload, Ct);

        Assert.Equal(RejectReason.DecryptFailed, later.Reason);
        Assert.Equal(RejectReason.DecryptFailed, removed.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_expiry_is_added_to_a_message_sent_without_one_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        var result = await serializer.DeserializeAsync(message.Header with { ExpiresAt = Start.AddDays(1) }, message.Payload, Ct);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_a_version_2_message_is_relabelled_as_version_1_rejects_with_DecryptFailed()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), new StageOptions { ExpiresIn = TimeSpan.FromMinutes(1) }, Ct);

        var relabelled = message.Header with { Encryption = message.Header.Encryption! with { Version = 1 }, ExpiresAt = null };

        Assert.Equal(RejectReason.DecryptFailed, (await serializer.DeserializeAsync(relabelled, message.Payload, Ct)).Reason);
    }

    [Fact]
    public async Task DeserializeAsync_reads_a_version_1_message_from_an_earlier_build()
    {
        var serializer = CreateWith(_k1);
        var sent = await serializer.SerializeAsync(Order(), new StageOptions { Tenant = "seller-42", ExpiresIn = TimeSpan.FromMinutes(1) }, Ct);
        var v1 = sent.Header with { Encryption = sent.Header.Encryption! with { Version = 1 } };
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(Order(), ShopJsonContext.Default.OrderPlaced);
        var payload = PayloadCipher.Encrypt(_k1.Material.Span, plaintext, PayloadAad.Build(v1.Id, v1.Contract, v1.Tenant, v1.ExpiresAt, v1.Encryption!));

        var result = await serializer.DeserializeAsync(v1, payload, Ct);

        Assert.True(result.IsSuccess, result.Detail);
        Assert.Equal(Order(), result.Message);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_contract_is_changed_rejects_with_DecryptFailed()
    {
        var contracts = new ContractRegistryBuilder()
            .Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, "orders", encrypt: true)
            .Add(Contracts.OrderPlacedName, 2, ShopJsonContext.Default.OrderPlacedV2, "orders", encrypt: true)
            .Build();
        var serializer = Create(new StaticMessageKeyProvider(_k1), contracts);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        var moved = message.Header with { Contract = new ContractKey(Contracts.OrderPlacedName, 2) };

        Assert.Equal(RejectReason.DecryptFailed, (await serializer.DeserializeAsync(moved, message.Payload, Ct)).Reason);
    }

    [Fact]
    public async Task DeserializeAsync_with_the_same_key_id_but_different_key_material_rejects_with_DecryptFailed()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        var result = await ReceiveAsync(CreateWith(MessageKey.Generate("k1")), message);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_receiver_does_not_know_the_key_id_rejects_with_UnknownKey()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        var result = await ReceiveAsync(CreateWith(_k2), message);

        Assert.Equal(RejectReason.UnknownKey, result.Reason);
        Assert.Contains("k1", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_rotation_old_messages_still_decrypt_and_new_messages_use_the_new_key()
    {
        var before = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        var rotated = CreateWith(_k2, _k1);
        var after = await rotated.SerializeAsync(Order(), ct: Ct);

        Assert.Equal("k1", before.Header.Encryption!.KeyId);
        Assert.Equal("k2", after.Header.Encryption!.KeyId);
        Assert.Equal(Order(), (await ReceiveAsync(rotated, before)).Message);
        Assert.Equal(Order(), (await ReceiveAsync(rotated, after)).Message);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_message_is_plaintext_but_the_contract_requires_encryption_rejects_with_EncryptionRequired()
    {
        var plain = await Create(null, Registry(encryptOrders: false)).SerializeAsync(Order(), ct: Ct);

        var result = await ReceiveAsync(CreateWith(_k1), plain);

        Assert.Equal(RejectReason.EncryptionRequired, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_decrypts_a_message_whose_contract_is_not_marked_encrypted_when_a_provider_is_configured()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);
        var receiver = Create(new StaticMessageKeyProvider(_k1), Registry(encryptOrders: false));

        var result = await ReceiveAsync(receiver, message);

        Assert.Equal(Order(), result.Message);
    }

    [Fact]
    public async Task DeserializeAsync_of_an_encrypted_message_with_no_provider_rejects_with_UnknownKey()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);

        var result = await ReceiveAsync(Create(null, Registry(encryptOrders: false)), message);

        Assert.Equal(RejectReason.UnknownKey, result.Reason);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_provider_fails_the_failure_propagates_so_the_message_is_redelivered()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);
        var provider = new RecordingKeyProvider(new StaticMessageKeyProvider(_k1)) { Failure = new TimeoutException("vault down") };

        await Assert.ThrowsAsync<TimeoutException>(async () => await ReceiveAsync(Create(provider), message));
    }

    [Fact]
    public async Task DeserializeAsync_checks_size_before_asking_the_provider_for_a_key()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), ct: Ct);
        var provider = new RecordingKeyProvider(new StaticMessageKeyProvider(_k1));

        var result = await ReceiveAsync(Create(provider, maxPayload: 10), message);

        Assert.Equal(RejectReason.Oversize, result.Reason);
        Assert.Equal(0, provider.KeyCalls);
    }

    [Fact]
    public async Task DeserializeAsync_checks_expiry_before_asking_the_provider_for_a_key()
    {
        var message = await CreateWith(_k1).SerializeAsync(Order(), new StageOptions { ExpiresIn = TimeSpan.FromMinutes(1) }, Ct);
        _time.Advance(TimeSpan.FromMinutes(2));
        var provider = new RecordingKeyProvider(new StaticMessageKeyProvider(_k1));

        var result = await ReceiveAsync(Create(provider), message);

        Assert.Equal(RejectReason.Expired, result.Reason);
        Assert.Equal(0, provider.KeyCalls);
    }

    [Fact]
    public async Task DeserializeAsync_when_the_plaintext_authenticates_but_is_not_the_contract_rejects_with_DecodeFailed()
    {
        var serializer = CreateWith(_k1);
        var header = (await serializer.SerializeAsync(Order(), ct: Ct)).Header;
        var aad = PayloadAad.Build(header.Id, header.Contract, header.Tenant, header.ExpiresAt, header.Encryption!);
        var forged = PayloadCipher.Encrypt(_k1.Material.Span, Encoding.UTF8.GetBytes("not json"), aad);

        var result = await serializer.DeserializeAsync(header, forged, Ct);

        Assert.Equal(RejectReason.DecodeFailed, result.Reason);
    }

    [Fact]
    public async Task Rejections_never_contain_plaintext_or_key_material()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);
        var altered = message.Payload.ToArray();
        altered[^1] ^= 1;
        var results = new[]
        {
            await serializer.DeserializeAsync(message.Header, altered, Ct),
            await ReceiveAsync(CreateWith(_k2), message),
            await ReceiveAsync(CreateWith(MessageKey.Generate("k1")), message),
        };

        foreach (var result in results)
        {
            Assert.DoesNotContain("SKU-SECRET-1", result.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(_k1.Material.Span), result.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(_k1.Material.Span), result.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DeserializeAsync_when_cancelled_throws()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await serializer.DeserializeAsync(message.Header, message.Payload, cts.Token));
    }

    // The synchronous overload cannot call an asynchronous provider, so it refuses instead of guessing.

    [Fact]
    public async Task Deserialize_of_an_encrypted_message_refuses_without_throwing()
    {
        var serializer = CreateWith(_k1);
        var message = await serializer.SerializeAsync(Order(), ct: Ct);

        var result = serializer.Deserialize(message.Header, message.Payload);

        Assert.Equal(RejectReason.DecryptFailed, result.Reason);
        Assert.Contains("DeserializeAsync", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deserialize_of_a_plaintext_message_for_an_encrypted_contract_rejects_with_EncryptionRequired()
    {
        var plain = await Create(null, Registry(encryptOrders: false)).SerializeAsync(Order(), ct: Ct);

        var result = CreateWith(_k1).Deserialize(plain.Header, plain.Payload);

        Assert.Equal(RejectReason.EncryptionRequired, result.Reason);
    }
}
