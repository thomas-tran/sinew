using System;
using System.Linq;
using System.Security.Cryptography;

namespace Sinew.Messaging.Tests.Encryption;

public class MessageKeyTests
{
    private static byte[] Material() => RandomNumberGenerator.GetBytes(MessageKey.SizeInBytes);

    [Fact]
    public void Constructor_keeps_the_id()
    {
        var key = new MessageKey("orders-2026-12", Material());

        Assert.Equal("orders-2026-12", key.Id);
    }

    [Theory]
        [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void Constructor_when_material_is_not_256_bits_throws_and_does_not_echo_the_bytes(int length)
    {
        var material = RandomNumberGenerator.GetBytes(length);

        var ex = Assert.Throws<ArgumentException>(() => new MessageKey("k1", material));

        Assert.Contains("32 bytes", ex.Message);
        Assert.DoesNotContain(Convert.ToHexString(material), ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(material), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_when_material_is_empty_throws()
    {
        Assert.Throws<ArgumentException>(() => new MessageKey("k1", []));
    }

    [Fact]
    public void Constructor_copies_the_material_so_the_caller_can_clear_its_buffer()
    {
        var material = Material();
        var expected = material.ToArray();
        var key = new MessageKey("k1", material);

        Array.Clear(material);

        Assert.True(key.Material.Span.SequenceEqual(expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("has space")]
    [InlineData("a:b")]
    [InlineData("line\nbreak")]
    [InlineData("café")]
    public void Constructor_when_the_id_has_characters_outside_the_allowed_set_throws(string id)
    {
        Assert.Throws<ArgumentException>(() => new MessageKey(id, Material()));
    }

    [Fact]
    public void Constructor_when_the_id_is_longer_than_64_characters_throws()
    {
        Assert.Throws<ArgumentException>(() => new MessageKey(new string('a', 65), Material()));
        _ = new MessageKey(new string('a', 64), Material());
    }

    [Theory]
    [InlineData("k1", true)]
    [InlineData("orders.2026-12_a", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData(null, false)]
    public void IsValidId_applies_the_same_rule(string? id, bool expected)
    {
        Assert.Equal(expected, MessageKey.IsValidId(id));
    }

    [Fact]
    public void ToString_names_the_id_and_never_the_material()
    {
        var material = Material();
        var key = new MessageKey("k1", material);

        var text = key.ToString();

        Assert.Contains("k1", text);
        Assert.DoesNotContain(Convert.ToHexString(material), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(material), text, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_creates_distinct_random_keys()
    {
        var a = MessageKey.Generate("a");
        var b = MessageKey.Generate("b");

        Assert.False(a.Material.Span.SequenceEqual(b.Material.Span));
        Assert.Equal(MessageKey.SizeInBytes, a.Material.Length);
    }
}
