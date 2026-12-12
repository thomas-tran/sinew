using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Sinew.Messaging.Tests;

public class EnvelopeFormatTests
{
    [Fact]
    public void Write_then_TryRead_round_trips_every_field()
    {
        var header = Samples.FullHeader();

        var ok = EnvelopeFormat.TryRead(EnvelopeFormat.Write(header), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, parsed);
    }

    [Fact]
    public void Write_then_TryRead_round_trips_a_header_with_only_required_fields()
    {
        var header = Samples.MinimalHeader();

        var ok = EnvelopeFormat.TryRead(EnvelopeFormat.Write(header), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, parsed);
    }

    [Fact]
    public void Write_matches_the_golden_file_for_wire_format_version_1()
    {
        var golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "envelope-v1.json")).Trim();

        var written = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.FullHeader()));

        Assert.Equal(golden, written);
    }

    [Fact]
    public void TryRead_reads_the_golden_file_for_wire_format_version_1()
    {
        var golden = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "envelope-v1.json"));

        var ok = EnvelopeFormat.TryRead(golden, out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Samples.FullHeader(), parsed);
    }

    [Fact]
    public void Version_is_independent_of_the_package_version()
    {
        Assert.Equal(1, EnvelopeFormat.Version);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("source")]
    [InlineData("type")]
    [InlineData("time")]
    [InlineData("specversion")]
    [InlineData("datacontenttype")]
    public void TryRead_when_a_required_attribute_is_missing_fails_and_names_it(string attribute)
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader()));
        var without = RemoveProperty(json, attribute);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(without), out var parsed, out var error);

        Assert.False(ok);
        Assert.Null(parsed);
        Assert.Contains(attribute, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_when_the_format_version_is_newer_than_supported_fails()
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader()))
            .Replace("\"sinewenvversion\":\"1\"", "\"sinewenvversion\":\"3\"", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.Contains("version", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_ignores_unknown_extensions()
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader()))
            .Replace("{", "{\"futureextension\":\"x\",", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Samples.MinimalHeader(), parsed);
    }

    [Theory]
    [InlineData("\"tenant\":\"a\",\"tenant\":\"b\"")]
    [InlineData("\"id\":\"other\"")]
    public void TryRead_refuses_a_duplicate_property(string extra)
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader())).Replace("{", "{" + extra + ",", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out _);

        Assert.False(ok);
        Assert.Null(parsed);
    }

    [Theory]
    [InlineData("\"tenant\":5")]
    [InlineData("\"orderingkey\":null")]
    [InlineData("\"subject\":true")]
    [InlineData("\"headers\":\"x\"")]
    [InlineData("\"headers\":{\"x-channel\":1}")]
    public void TryRead_refuses_a_known_attribute_that_is_not_a_string(string extra)
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader())).Replace("{", "{" + extra + ",", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void TryRead_ignores_an_unknown_extension_that_is_not_a_string()
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader())).Replace("{", "{\"futureextension\":5,", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Samples.MinimalHeader(), parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"id\":")]
    public void TryRead_when_the_bytes_are_not_an_envelope_fails_without_throwing(string text)
    {
        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(text), out var parsed, out var error);

        Assert.False(ok);
        Assert.Null(parsed);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void TryRead_accepts_an_id_that_is_not_a_guid()
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.MinimalHeader()))
            .Replace("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d", "ORD-2026/12-1", StringComparison.Ordinal);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal("ORD-2026/12-1", parsed?.Id);
    }

    [Fact]
    public void Write_stores_the_wire_name_and_never_a_clr_type_name()
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.FullHeader()));

        Assert.Contains("orders.order-placed", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Sinew.Messaging", json, StringComparison.Ordinal);
    }

    private static string RemoveProperty(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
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
