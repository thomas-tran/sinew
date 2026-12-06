using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Sinew.Messaging.Tests.Encryption;

public class PayloadCipherTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("aad");
    private static readonly byte[] Plaintext = Encoding.UTF8.GetBytes("""{"orderId":"1","sku":"SKU-1"}""");

    [Fact]
    public void Encrypt_then_TryDecrypt_returns_the_plaintext()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        var ok = PayloadCipher.TryDecrypt(Key, sealedPayload, Aad, out var plaintext);

        Assert.True(ok);
        Assert.Equal(Plaintext, plaintext);
    }

    [Fact]
    public void Encrypt_output_is_nonce_then_ciphertext_then_tag_adding_28_bytes()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.Equal(Plaintext.Length + 28, sealedPayload.Length);
        Assert.Equal(28, PayloadCipher.Overhead);
    }

    [Fact]
    public void Encrypt_does_not_contain_the_plaintext()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.Equal(-1, sealedPayload.AsSpan().IndexOf(Plaintext));
        Assert.Equal(-1, sealedPayload.AsSpan().IndexOf("SKU-1"u8));
    }

    [Fact]
    public void Encrypt_of_empty_plaintext_round_trips()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, [], Aad);

        Assert.True(PayloadCipher.TryDecrypt(Key, sealedPayload, Aad, out var plaintext));
        Assert.Empty(plaintext);
    }

    [Fact]
    public void Encrypt_twice_gives_different_output_because_the_nonce_is_random()
    {
        var first = PayloadCipher.Encrypt(Key, Plaintext, Aad);
        var second = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Nonces_are_unique_over_a_large_sample()
    {
        // 2^18 draws from 2^96 values: the chance of any repeat is about 2^-61, so a repeat means the nonce source is broken.
        const int Samples = 1 << 18;
        var seen = new HashSet<Guid>(Samples);
        var nonce = new byte[16];

        for (var i = 0; i < Samples; i++)
        {
            var sealedPayload = PayloadCipher.Encrypt(Key, [], Aad);
            nonce.AsSpan().Clear();
            sealedPayload.AsSpan(0, PayloadCipher.NonceSize).CopyTo(nonce);
            Assert.True(seen.Add(new Guid(nonce)), $"Nonce repeated at sample {i}.");
        }
    }

    [Theory]
    [MemberData(nameof(EveryByteIndex))]
    public void TryDecrypt_when_any_single_bit_of_the_sealed_payload_is_flipped_fails(int index)
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);
        sealedPayload[index] ^= 0x01;

        var ok = PayloadCipher.TryDecrypt(Key, sealedPayload, Aad, out var plaintext);

        Assert.False(ok);
        Assert.Null(plaintext);
    }

    public static TheoryData<int> EveryByteIndex()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < Plaintext.Length + 28; i++)
        {
            data.Add(i);
        }

        return data;
    }

    [Fact]
    public void TryDecrypt_with_a_different_key_fails()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.False(PayloadCipher.TryDecrypt(RandomNumberGenerator.GetBytes(32), sealedPayload, Aad, out _));
    }

    [Fact]
    public void TryDecrypt_with_different_associated_data_fails()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.False(PayloadCipher.TryDecrypt(Key, sealedPayload, Encoding.UTF8.GetBytes("aae"), out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(27)]
    public void TryDecrypt_when_the_input_is_shorter_than_nonce_plus_tag_fails_without_throwing(int length)
    {
        Assert.False(PayloadCipher.TryDecrypt(Key, new byte[length], Aad, out _));
    }

    [Fact]
    public void TryDecrypt_when_truncated_or_extended_fails()
    {
        var sealedPayload = PayloadCipher.Encrypt(Key, Plaintext, Aad);

        Assert.False(PayloadCipher.TryDecrypt(Key, sealedPayload.AsSpan(0, sealedPayload.Length - 1), Aad, out _));
        Assert.False(PayloadCipher.TryDecrypt(Key, sealedPayload.Concat(new byte[] { 0 }).ToArray(), Aad, out _));
    }

    [Fact]
    public void Encrypt_when_the_key_is_not_256_bits_throws()
    {
        Assert.Throws<ArgumentException>(() => PayloadCipher.Encrypt(new byte[16], Plaintext, Aad));
    }
}
