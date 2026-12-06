using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Sinew.Messaging;

/// <summary>
/// Reads and writes the stored form of an <see cref="EnvelopeHeader"/>: one UTF-8 JSON object that uses the CloudEvents
/// attribute names, so any JSON parser can read it. The format has its own version, <see cref="Version"/>, which changes
/// only when the layout changes and is unrelated to the package version.
/// </summary>
public static class EnvelopeFormat
{
    /// <summary>The wire format version this build writes and the highest it reads.</summary>
    public const int Version = 1;

    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    // A hostile envelope must not cause deep recursion; a real header is one level deep plus the "headers" object.
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 4 };

    private static readonly string[] RequiredAttributes =
    [
        Attributes.SpecVersion, Attributes.Id, Attributes.Source, Attributes.Type, Attributes.Time, Attributes.DataContentType,
    ];

    /// <summary>Serializes the header.</summary>
    /// <param name="header">The header to write.</param>
    /// <returns>UTF-8 JSON bytes.</returns>
    public static byte[] Write(EnvelopeHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString(Attributes.SpecVersion, "1.0");
            writer.WriteString(Attributes.Id, header.Id.ToString("D", CultureInfo.InvariantCulture));
            writer.WriteString(Attributes.Source, header.Source);
            writer.WriteString(Attributes.Type, header.Contract.Name);
            writer.WriteString(Attributes.Time, FormatTime(header.Time));
            writer.WriteString(Attributes.DataSchema, header.Contract.DataSchema);
            writer.WriteString(Attributes.DataContentType, header.ContentType);
            WriteOptional(writer, Attributes.Subject, header.Subject);
            WriteOptional(writer, Attributes.CorrelationId, header.CorrelationId?.ToString("D", CultureInfo.InvariantCulture));
            WriteOptional(writer, Attributes.CausationId, header.CausationId?.ToString("D", CultureInfo.InvariantCulture));
            WriteOptional(writer, Attributes.Tenant, header.Tenant);
            WriteOptional(writer, Attributes.OrderingKey, header.OrderingKey);
            WriteOptional(writer, Attributes.ExpiresAt, header.ExpiresAt is { } expires ? FormatTime(expires) : null);
            WriteOptional(writer, Attributes.OriginSubject, header.OriginSubject);
            writer.WriteString(Attributes.FormatVersion, Version.ToString(CultureInfo.InvariantCulture));
            if (header.Headers.Count > 0)
            {
                writer.WriteStartObject(Attributes.Headers);
                foreach (var (name, value) in header.Headers.OrderBy(h => h.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(name, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>Parses a stored header. Expected failures are values: a hostile or damaged envelope never throws.</summary>
    /// <param name="bytes">The stored bytes.</param>
    /// <param name="header">The parsed header when the method returns <see langword="true"/>.</param>
    /// <param name="error">What is wrong, when the method returns <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the bytes are a valid envelope of a supported version.</returns>
    public static bool TryRead(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out EnvelopeHeader? header, [NotNullWhen(false)] out string? error)
    {
        header = null;
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), ReadOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The envelope is not a JSON object.";
                return false;
            }

            var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string>? headers = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == Attributes.Headers && property.Value.ValueKind == JsonValueKind.Object)
                {
                    headers = ReadHeaders(property.Value);
                }
                else if (property.Value.ValueKind == JsonValueKind.String)
                {
                    attributes[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }

            return TryBuild(attributes, headers, out header, out error);
        }
        catch (JsonException)
        {
            error = "The envelope is not valid JSON.";
            return false;
        }
    }

    /// <summary>Builds a header from attribute name and value pairs. Shared by the stored form and the transport header mapping.</summary>
    internal static bool TryBuild(
        IReadOnlyDictionary<string, string> attributes,
        IReadOnlyDictionary<string, string>? headers,
        [NotNullWhen(true)] out EnvelopeHeader? header,
        [NotNullWhen(false)] out string? error)
    {
        header = null;

        foreach (var required in RequiredAttributes)
        {
            if (!attributes.TryGetValue(required, out var present) || present.Length == 0)
            {
                error = "The envelope lacks the required attribute '" + required + "'.";
                return false;
            }
        }

        if (attributes[Attributes.SpecVersion] != "1.0")
        {
            error = "The envelope specversion '" + attributes[Attributes.SpecVersion] + "' is not supported; expected '1.0'.";
            return false;
        }

        if (attributes.TryGetValue(Attributes.FormatVersion, out var formatVersion)
            && (!int.TryParse(formatVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion) || parsedVersion < 1 || parsedVersion > Version))
        {
            error = "The envelope format version '" + formatVersion + "' is not supported; this build reads versions 1 to " + Version.ToString(CultureInfo.InvariantCulture) + ".";
            return false;
        }

        if (!Guid.TryParseExact(attributes[Attributes.Id], "D", out var id))
        {
            error = "The envelope attribute 'id' is not a UUID.";
            return false;
        }

        if (!TryParseTime(attributes[Attributes.Time], out var time))
        {
            error = "The envelope attribute 'time' is not a UTC timestamp.";
            return false;
        }

        var name = attributes[Attributes.Type];
        var contract = new ContractKey(name, 0);
        if (attributes.TryGetValue(Attributes.DataSchema, out var dataSchema) && !ContractKey.TryParseDataSchema(dataSchema, name, out contract))
        {
            error = "The envelope attribute 'dataschema' does not name contract '" + name + "' with a version.";
            return false;
        }

        if (!TryGetGuid(attributes, Attributes.CorrelationId, out var correlation, out error)
            || !TryGetGuid(attributes, Attributes.CausationId, out var causation, out error))
        {
            return false;
        }

        DateTimeOffset? expiresAt = null;
        if (attributes.TryGetValue(Attributes.ExpiresAt, out var expiresText))
        {
            if (!TryParseTime(expiresText, out var expires))
            {
                error = "The envelope attribute 'expiresat' is not a UTC timestamp.";
                return false;
            }

            expiresAt = expires;
        }

        header = new EnvelopeHeader
        {
            Id = id,
            Source = attributes[Attributes.Source],
            Contract = contract,
            Time = time,
            ContentType = attributes[Attributes.DataContentType],
            Subject = Optional(attributes, Attributes.Subject),
            CorrelationId = correlation,
            CausationId = causation,
            Tenant = Optional(attributes, Attributes.Tenant),
            OrderingKey = Optional(attributes, Attributes.OrderingKey),
            ExpiresAt = expiresAt,
            OriginSubject = Optional(attributes, Attributes.OriginSubject),
            Headers = headers is { Count: > 0 } ? headers : new Dictionary<string, string>(),
        };
        error = null;
        return true;
    }

    internal static string FormatTime(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    internal static bool TryParseTime(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time);

    private static Dictionary<string, string> ReadHeaders(JsonElement element)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                headers[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }

        return headers;
    }

    private static bool TryGetGuid(IReadOnlyDictionary<string, string> attributes, string name, out Guid? value, [NotNullWhen(false)] out string? error)
    {
        value = null;
        error = null;
        if (!attributes.TryGetValue(name, out var text))
        {
            return true;
        }

        if (!Guid.TryParseExact(text, "D", out var parsed))
        {
            error = "The envelope attribute '" + name + "' is not a UUID.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static string? Optional(IReadOnlyDictionary<string, string> attributes, string name) =>
        attributes.TryGetValue(name, out var value) ? value : null;

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>Attribute names. CloudEvents attributes and the Sinew extensions use the same lowercase names in every binding.</summary>
    internal static class Attributes
    {
        public const string SpecVersion = "specversion";
        public const string Id = "id";
        public const string Source = "source";
        public const string Type = "type";
        public const string Time = "time";
        public const string DataSchema = "dataschema";
        public const string DataContentType = "datacontenttype";
        public const string Subject = "subject";
        public const string CorrelationId = "correlationid";
        public const string CausationId = "causationid";
        public const string Tenant = "tenant";
        public const string OrderingKey = "orderingkey";
        public const string ExpiresAt = "expiresat";
        public const string OriginSubject = "originsub";
        public const string FormatVersion = "sinewenvversion";
        public const string Headers = "headers";
    }
}
