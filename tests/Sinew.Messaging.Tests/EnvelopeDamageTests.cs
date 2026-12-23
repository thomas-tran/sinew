using System;
using System.Linq;
using System.Text;

namespace Sinew.Messaging.Tests;

/// <summary>
/// Which stored envelopes no build can read. The relay may park only those: an envelope a newer build wrote is fine and needs a newer relay.
/// </summary>
public class EnvelopeDamageTests
{
    private const string Valid = """
        {"specversion":"1.0","id":"m-1","source":"orders","type":"shop.order-placed","time":"2026-12-05T10:00:00.000Z","datacontenttype":"application/json","sinewenvversion":"1"}
        """;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] WithInvalidUtf8In(string value)
    {
        var bytes = Utf8(Valid);
        var at = bytes.AsSpan().IndexOf(Utf8(value));
        bytes[at] = 0xFF;
        return bytes;
    }

    /// <summary>TryRead promises that a damaged envelope never throws; JSON accepts these bytes and fails only when the text is read.</summary>
    [Fact]
    public void A_text_value_that_is_not_valid_utf8_is_refused_without_an_exception()
    {
        var read = EnvelopeFormat.TryRead(WithInvalidUtf8In("m-1"), out _, out var error);

        Assert.False(read);
        Assert.Equal("The envelope holds text that is not valid UTF-8.", error);
    }

    [Fact]
    public void An_unpaired_surrogate_escape_is_refused_without_an_exception()
    {
        var read = EnvelopeFormat.TryRead(Utf8(Valid.Replace("m-1", "\\ud800", StringComparison.Ordinal)), out _, out var error);

        Assert.False(read);
        Assert.NotNull(error);
    }

    [Fact]
    public void A_readable_envelope_is_not_damaged() => Assert.False(EnvelopeFormat.IsDamaged(Utf8(Valid), out _));

    public static TheoryData<string, byte[]> Damaged => new()
    {
        { "empty", [] },
        { "not JSON", [0xFF, 0xFE, 0xFD] },
        { "truncated", Utf8(Valid)[..60] },
        { "not an object", "[1,2]"u8.ToArray() },
        { "an attribute is missing", Utf8(Valid.Replace("\"id\":\"m-1\",", string.Empty, StringComparison.Ordinal)) },
        { "an attribute is not a string", Utf8(Valid.Replace("\"m-1\"", "7", StringComparison.Ordinal)) },
        { "the time is malformed", Utf8(Valid.Replace("2026-12-05T10:00:00.000Z", "yesterday", StringComparison.Ordinal)) },
        { "a name is repeated", Utf8(Valid.Replace("\"id\":\"m-1\"", "\"id\":\"m-1\",\"id\":\"m-2\"", StringComparison.Ordinal)) },
        { "a value is not UTF-8", WithInvalidUtf8In("m-1") },
    };

    [Theory]
    [MemberData(nameof(Damaged))]
    public void An_envelope_no_build_can_read_is_damaged(string what, byte[] envelope)
    {
        Assert.True(EnvelopeFormat.IsDamaged(envelope, out var problem), what);
        Assert.NotEmpty(problem);
    }

    public static TheoryData<string, string> FromAnotherBuild => new()
    {
        { "a later format version", Valid.Replace("\"sinewenvversion\":\"1\"", "\"sinewenvversion\":\"3\"", StringComparison.Ordinal) },
        { "a later format version without the attributes this build requires", """{"specversion":"1.0","sinewenvversion":"3","ident":"m-1"}""" },
        { "a format version that is not a number", Valid.Replace("\"sinewenvversion\":\"1\"", "\"sinewenvversion\":\"next\"", StringComparison.Ordinal) },
        { "a format version of another JSON type", Valid.Replace("\"sinewenvversion\":\"1\"", "\"sinewenvversion\":3", StringComparison.Ordinal) },
        { "another CloudEvents version", Valid.Replace("\"specversion\":\"1.0\"", "\"specversion\":\"2.0\"", StringComparison.Ordinal) },
        { "another encryption algorithm", Encrypted("A512GCM", "1") },
        { "another encryption scheme", Encrypted("A256GCM", "99") },
    };

    private static string Encrypted(string algorithm, string scheme) => Valid.Replace(
        "\"sinewenvversion\":\"1\"",
        $"\"sinewencalg\":\"{algorithm}\",\"sinewenckeyid\":\"key-1\",\"sinewencver\":\"{scheme}\",\"sinewenvversion\":\"2\"",
        StringComparison.Ordinal);

    /// <summary>During a rolling deployment the old relay meets these rows. They are not damaged, so it must leave them for the new one.</summary>
    [Theory]
    [MemberData(nameof(FromAnotherBuild))]
    public void An_envelope_that_claims_a_format_this_build_does_not_know_is_not_damaged(string what, string envelope)
    {
        Assert.False(EnvelopeFormat.TryRead(Utf8(envelope), out _, out _), what);
        Assert.False(EnvelopeFormat.IsDamaged(Utf8(envelope), out _), what);
    }
}
