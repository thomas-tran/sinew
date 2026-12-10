using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Sinew.Messaging.Tests.Encryption;

public class EncryptedEnvelopeTests
{
    private static EnvelopeHeader Encrypted(string keyId = "orders-2026-12") =>
        Samples.FullHeader() with { Encryption = new PayloadEncryption(keyId, PayloadEncryption.AesGcm256, PayloadEncryption.CurrentVersion) };

    private static string Json(EnvelopeHeader header) => Encoding.UTF8.GetString(EnvelopeFormat.Write(header));

    private static string Golden() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "envelope-v2-encrypted.json")).Trim();

    [Fact]
    public void Write_matches_the_golden_file_for_an_encrypted_envelope()
    {
        Assert.Equal(Golden(), Json(Encrypted()));
    }

    [Fact]
    public void TryRead_reads_the_golden_file_for_an_encrypted_envelope()
    {
        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(Golden()), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Encrypted(), parsed);
    }

    [Fact]
    public void Write_of_a_plaintext_envelope_keeps_format_version_1_and_adds_no_encryption_attributes()
    {
        var json = Json(Samples.FullHeader());

        Assert.Contains("\"sinewenvversion\":\"1\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sinewenc", json, StringComparison.Ordinal);
    }

    [Fact]
    public void EncryptedVersion_is_the_highest_version_this_build_reads()
    {
        Assert.Equal(2, EnvelopeFormat.EncryptedVersion);
    }

    [Fact]
    public void Envelopes_that_differ_only_in_encryption_are_not_equal()
    {
        Assert.NotEqual(Samples.FullHeader(), Encrypted());
        Assert.NotEqual(Encrypted("k1"), Encrypted("k2"));
    }

    [Fact]
    public void Header_mapping_round_trips_the_encryption_attributes()
    {
        var headers = CloudEventsHeaders.Write(Encrypted());

        var ok = CloudEventsHeaders.TryRead(headers, out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Encrypted(), parsed);
        Assert.Equal("A256GCM", headers["ce_sinewencalg"]);
        Assert.Equal("orders-2026-12", headers["ce_sinewenckeyid"]);
        Assert.Equal("2", headers["ce_sinewencver"]);
        Assert.Equal("2", headers["ce_sinewenvversion"]);
    }

    [Theory]
    [InlineData("sinewencalg")]
    [InlineData("sinewenckeyid")]
    [InlineData("sinewencver")]
    public void TryRead_when_only_part_of_the_encryption_attributes_is_present_fails_and_names_the_missing_one(string missing)
    {
        var json = RemoveProperty(Json(Encrypted()), missing);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out var error);

        Assert.False(ok);
        Assert.Null(parsed);
        Assert.Contains(missing, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_when_the_algorithm_is_not_supported_fails()
    {
        var json = Json(Encrypted()).Replace("\"sinewencalg\":\"A256GCM\"", "\"sinewencalg\":\"ROT13\"", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.Contains("algorithm", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_when_the_scheme_version_is_not_supported_fails()
    {
        var json = Json(Encrypted()).Replace("\"sinewencver\":\"2\"", "\"sinewencver\":\"3\"", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.Contains("scheme version", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_reads_scheme_version_1_written_by_earlier_builds()
    {
        var json = Golden().Replace("\"sinewencver\":\"2\"", "\"sinewencver\":\"1\"", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(1, parsed!.Encryption!.Version);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("")]
    public void TryRead_when_the_key_id_has_unsafe_characters_fails_and_does_not_echo_it(string keyId)
    {
        var json = Json(Encrypted()).Replace("orders-2026-12", keyId, StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        if (keyId.Length > 0)
        {
            Assert.DoesNotContain(keyId, error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("1")]
    public void TryRead_when_encryption_is_declared_under_a_format_version_that_predates_it_fails(string version)
    {
        var json = Json(Encrypted()).Replace("\"sinewenvversion\":\"2\"", $"\"sinewenvversion\":\"{version}\"", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.Contains("format version", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_when_encryption_is_declared_with_no_format_version_fails()
    {
        var json = RemoveProperty(Json(Encrypted()), "sinewenvversion");

        Assert.False(EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out _));
    }

    [Fact]
    public void TryRead_when_the_format_version_is_above_the_highest_known_fails()
    {
        var json = Json(Encrypted()).Replace("\"sinewenvversion\":\"2\"", "\"sinewenvversion\":\"3\"", StringComparison.Ordinal);

        Assert.False(EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out _));
    }

    [Fact]
    public void Header_mapping_when_only_part_of_the_encryption_attributes_is_present_fails()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Encrypted()));
        headers.Remove("ce_sinewenckeyid");

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out _));
    }

    private static string RemoveProperty(string json, string name)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name != name)
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
