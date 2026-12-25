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
    /// <summary>The wire format version this build writes for a plaintext message.</summary>
    public const int Version = 1;

    /// <summary>
    /// The wire format version of a message whose payload is encrypted, and the highest version this build reads. Encrypted
    /// messages carry a higher version than plaintext ones so a reader that predates encryption refuses them as an unsupported
    /// format instead of trying to decode ciphertext as the payload.
    /// </summary>
    public const int EncryptedVersion = 2;

    /// <summary>
    /// The longest message ID, correlation ID, causation ID, business key name or business key value, in UTF-16 code units
    /// (<see cref="string.Length"/>). 128 is the limit of the narrowest column and broker field the library targets (the SQL Server
    /// <c>message_id</c> column and the Service Bus <c>MessageId</c>). A longer value is refused at staging and never truncated, because
    /// two long IDs that differ only at the end would collide.
    /// </summary>
    public const int MaxIdLength = 128;

    /// <summary>
    /// Checks an identifier by the rule every envelope ID follows: not empty, at most <see cref="MaxIdLength"/> characters, no control
    /// characters. A wire profile uses it for IDs it reads from a foreign message, so those obey the same limit as IDs Sinew writes.
    /// </summary>
    /// <param name="subject">What the value is, as it should read in a sentence, for example <c>message ID</c>.</param>
    /// <param name="value">The value.</param>
    /// <param name="problem">The sentence, when the method returns <see langword="false"/>. It never contains the value.</param>
    /// <returns><see langword="true"/> when the value is acceptable.</returns>
    public static bool TryCheckId(string subject, string value, [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(value);
        return IdRules.TryCheck(subject, value, out problem);
    }

    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    // A hostile envelope must not cause deep recursion; a real header is one level deep plus the "headers" object. A repeated name is
    // refused because parsers disagree on which value wins.
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 4, AllowDuplicateProperties = false };

    // A future writer may add attributes of any JSON type, which this reader ignores. A known attribute must be a string, because
    // dropping it would silently change the meaning of the message (a tenant that is not a string would read as no tenant).
    private static readonly HashSet<string> KnownAttributes = new(StringComparer.Ordinal)
    {
        Attributes.SpecVersion, Attributes.Id, Attributes.Source, Attributes.Type, Attributes.Time, Attributes.DataSchema,
        Attributes.DataContentType, Attributes.Subject, Attributes.CorrelationId, Attributes.CausationId, Attributes.BusinessKeyName,
        Attributes.BusinessKeyValue, Attributes.ClaimCheck, Attributes.Tenant, Attributes.OrderingKey, Attributes.ExpiresAt,
        Attributes.OriginSubject, Attributes.FormatVersion, Attributes.EncryptionAlgorithm, Attributes.EncryptionKeyId, Attributes.EncryptionVersion,
    };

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
            writer.WriteString(Attributes.Id, header.Id);
            writer.WriteString(Attributes.Source, header.Source);
            writer.WriteString(Attributes.Type, header.Contract.Name);
            writer.WriteString(Attributes.Time, FormatTime(header.Time));
            writer.WriteString(Attributes.DataSchema, header.Contract.DataSchema);
            writer.WriteString(Attributes.DataContentType, header.ContentType);
            WriteOptional(writer, Attributes.Subject, header.Subject);
            WriteOptional(writer, Attributes.CorrelationId, header.CorrelationId);
            WriteOptional(writer, Attributes.CausationId, header.CausationId);
            if (header.BusinessKey is { } businessKey)
            {
                writer.WriteString(Attributes.BusinessKeyName, businessKey.Name);
                writer.WriteString(Attributes.BusinessKeyValue, businessKey.Value);
            }

            WriteOptional(writer, Attributes.ClaimCheck, header.ClaimCheck);
            WriteOptional(writer, Attributes.Tenant, header.Tenant);
            WriteOptional(writer, Attributes.OrderingKey, header.OrderingKey);
            WriteOptional(writer, Attributes.ExpiresAt, header.ExpiresAt is { } expires ? FormatTime(expires) : null);
            WriteOptional(writer, Attributes.OriginSubject, header.OriginSubject);
            if (header.Encryption is { } encryption)
            {
                writer.WriteString(Attributes.EncryptionAlgorithm, encryption.Algorithm);
                writer.WriteString(Attributes.EncryptionKeyId, encryption.KeyId);
                writer.WriteString(Attributes.EncryptionVersion, encryption.Version.ToString(CultureInfo.InvariantCulture));
            }

            writer.WriteString(Attributes.FormatVersion, VersionOf(header).ToString(CultureInfo.InvariantCulture));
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
                if (property.Name == Attributes.Headers)
                {
                    if (property.Value.ValueKind != JsonValueKind.Object || !TryReadHeaders(property.Value, out headers))
                    {
                        error = "The envelope 'headers' is not an object of strings.";
                        return false;
                    }
                }
                else if (property.Value.ValueKind == JsonValueKind.String)
                {
                    attributes[property.Name] = property.Value.GetString() ?? string.Empty;
                }
                else if (KnownAttributes.Contains(property.Name))
                {
                    error = "The envelope attribute '" + property.Name + "' is not a string.";
                    return false;
                }
            }

            return TryBuild(attributes, headers, out header, out error);
        }
        catch (JsonException)
        {
            error = "The envelope is not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            // The parser checks the encoding of a string only when it is read.
            error = "The envelope holds text that is not valid UTF-8.";
            return false;
        }
    }

    /// <summary>
    /// Whether the bytes are an envelope no build can read. An envelope this build cannot read but that claims a format this build does
    /// not know is not damaged: a newer build may have written it, and that build reads it.
    /// </summary>
    internal static bool IsDamaged(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? problem)
    {
        if (TryRead(bytes, out _, out problem) || ClaimsAnUnknownFormat(bytes))
        {
            problem = null;
            return false;
        }

        return true;
    }

    // Parses with the default limits, because a newer format may nest deeper or repeat a name.
    private static bool ClaimsAnUnknownFormat(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && (Claims(root, Attributes.SpecVersion, value => value != "1.0")
                    || Claims(root, Attributes.FormatVersion, value => !IsReadableVersion(value, out _))
                    || Claims(root, Attributes.EncryptionAlgorithm, value => value != PayloadEncryption.AesGcm256)
                    || Claims(root, Attributes.EncryptionVersion, value => !IsReadableScheme(value, out _)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Claims(JsonElement root, string attribute, Func<string, bool> isUnknown)
    {
        if (!root.TryGetProperty(attribute, out var value))
        {
            return false;
        }

        try
        {
            return value.ValueKind != JsonValueKind.String || isUnknown(value.GetString()!);
        }
        catch (InvalidOperationException)
        {
            // Not valid UTF-8, so what it claims cannot be told. The caller must not treat that as damage it is sure of.
            return true;
        }
    }

    private static bool IsReadableVersion(string text, out int version) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version is >= 1 and <= EncryptedVersion;

    private static bool IsReadableScheme(string text, out int scheme) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out scheme) && PayloadEncryption.IsReadable(scheme);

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
            error = "The envelope specversion " + WireText.Quote(attributes[Attributes.SpecVersion]) + " is not supported; expected '1.0'.";
            return false;
        }

        var parsedVersion = 0;
        if (attributes.TryGetValue(Attributes.FormatVersion, out var formatVersion)
            && !IsReadableVersion(formatVersion, out parsedVersion))
        {
            error = "The envelope format version " + WireText.Quote(formatVersion) + " is not supported; this build reads versions 1 to " + EncryptedVersion.ToString(CultureInfo.InvariantCulture) + ".";
            return false;
        }

        if (!TryReadEncryption(attributes, parsedVersion, out var encryption, out error))
        {
            return false;
        }

        var id = attributes[Attributes.Id];
        if (!IdRules.TryCheck("envelope attribute 'id'", id, out error))
        {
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
            error = "The envelope attribute 'dataschema' does not name contract " + WireText.Quote(name) + " with a version.";
            return false;
        }

        if (!TryGetId(attributes, Attributes.CorrelationId, out var correlation, out error)
            || !TryGetId(attributes, Attributes.CausationId, out var causation, out error)
            || !TryGetId(attributes, Attributes.Tenant, out var tenant, out error)
            || !TryGetBusinessKey(attributes, out var businessKey, out error)
            || !TryCheckFreeText(attributes, out error))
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
            BusinessKey = businessKey,
            ClaimCheck = Optional(attributes, Attributes.ClaimCheck),
            Tenant = tenant,
            OrderingKey = Optional(attributes, Attributes.OrderingKey),
            ExpiresAt = expiresAt,
            OriginSubject = Optional(attributes, Attributes.OriginSubject),
            Encryption = encryption,
            Headers = headers is { Count: > 0 } ? headers : new Dictionary<string, string>(),
        };
        error = null;
        return true;
    }

    /// <summary>The format version a header is written with: encrypted messages need a reader that knows about encryption.</summary>
    internal static int VersionOf(EnvelopeHeader header) => header.Encryption is null ? Version : EncryptedVersion;

    internal static string FormatTime(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    internal static bool TryParseTime(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time);

    private static bool TryReadHeaders(JsonElement element, [NotNullWhen(true)] out Dictionary<string, string>? headers)
    {
        headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                headers = null;
                return false;
            }

            headers[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return true;
    }

    // Strict on purpose: a half-described encryption block, an unknown algorithm or an unknown scheme could only be guessed at, and
    // guessing about ciphertext fails open (the payload would be handed to the decoder).
    private static bool TryReadEncryption(IReadOnlyDictionary<string, string> attributes, int formatVersion, out PayloadEncryption? encryption, [NotNullWhen(false)] out string? error)
    {
        encryption = null;
        error = null;
        string[] names = [Attributes.EncryptionAlgorithm, Attributes.EncryptionKeyId, Attributes.EncryptionVersion];
        if (!names.Any(attributes.ContainsKey))
        {
            return true;
        }

        foreach (var name in names)
        {
            if (!attributes.TryGetValue(name, out var present) || present.Length == 0)
            {
                error = "The envelope declares encryption but lacks the attribute '" + name + "'.";
                return false;
            }
        }

        var algorithm = attributes[Attributes.EncryptionAlgorithm];
        if (algorithm != PayloadEncryption.AesGcm256)
        {
            // The value comes from the wire; echo it only when it is short and plain, so an error line cannot carry attacker text.
            error = "The envelope encryption algorithm " + (MessageKey.IsValidId(algorithm) ? "'" + algorithm + "' " : string.Empty) + "is not supported; this build reads '" + PayloadEncryption.AesGcm256 + "'.";
            return false;
        }

        if (!IsReadableScheme(attributes[Attributes.EncryptionVersion], out var scheme))
        {
            error = "The envelope encryption scheme version is not supported; this build reads versions "
                + PayloadEncryption.FirstVersion.ToString(CultureInfo.InvariantCulture) + " to " + PayloadEncryption.CurrentVersion.ToString(CultureInfo.InvariantCulture) + ".";
            return false;
        }

        var keyId = attributes[Attributes.EncryptionKeyId];
        if (!MessageKey.IsValidId(keyId))
        {
            error = "The envelope encryption key id is not valid: a key id is 1 to " + MessageKey.MaxIdLength.ToString(CultureInfo.InvariantCulture) + " characters from A-Z, a-z, 0-9, '.', '_' and '-'.";
            return false;
        }

        if (formatVersion < EncryptedVersion)
        {
            error = "The envelope declares encryption under format version " + (formatVersion == 0 ? "(none)" : formatVersion.ToString(CultureInfo.InvariantCulture)) + "; encrypted messages use format version " + EncryptedVersion.ToString(CultureInfo.InvariantCulture) + ".";
            return false;
        }

        encryption = new PayloadEncryption(keyId, algorithm, scheme);
        return true;
    }

    private static bool TryGetId(IReadOnlyDictionary<string, string> attributes, string name, out string? value, [NotNullWhen(false)] out string? error)
    {
        value = null;
        error = null;
        if (!attributes.TryGetValue(name, out var text))
        {
            return true;
        }

        if (!IdRules.TryCheck("envelope attribute '" + name + "'", text, out error))
        {
            return false;
        }

        value = text;
        return true;
    }

    // Values with no length rule of their own still reach database columns and broker headers, where a control character breaks the write.
    private static bool TryCheckFreeText(IReadOnlyDictionary<string, string> attributes, [NotNullWhen(false)] out string? error)
    {
        string[] names = [Attributes.Source, Attributes.Type, Attributes.DataContentType, Attributes.Subject, Attributes.OrderingKey, Attributes.ClaimCheck, Attributes.OriginSubject];
        foreach (var name in names)
        {
            if (attributes.TryGetValue(name, out var text) && !IdRules.TryCheckText("envelope attribute '" + name + "'", text, out error))
            {
                return false;
            }
        }

        error = null;
        return true;
    }

    // The name and the value travel together: a half-described key could only be guessed at.
    private static bool TryGetBusinessKey(IReadOnlyDictionary<string, string> attributes, out BusinessKey? key, [NotNullWhen(false)] out string? error)
    {
        key = null;
        error = null;
        var hasName = attributes.TryGetValue(Attributes.BusinessKeyName, out var name);
        var hasValue = attributes.TryGetValue(Attributes.BusinessKeyValue, out var value);
        if (!hasName && !hasValue)
        {
            return true;
        }

        if (!hasName || !hasValue)
        {
            error = "The envelope declares a business key but lacks the attribute '" + (hasName ? Attributes.BusinessKeyValue : Attributes.BusinessKeyName) + "'.";
            return false;
        }

        if (!IdRules.TryCheck("envelope attribute '" + Attributes.BusinessKeyName + "'", name!, out error)
            || !IdRules.TryCheck("envelope attribute '" + Attributes.BusinessKeyValue + "'", value!, out error))
        {
            return false;
        }

        key = new BusinessKey(name!, value!);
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
        public const string BusinessKeyName = "businesskeyname";
        public const string BusinessKeyValue = "businesskey";
        public const string ClaimCheck = "claimcheck";
        public const string Tenant = "tenant";
        public const string OrderingKey = "orderingkey";
        public const string ExpiresAt = "expiresat";
        public const string OriginSubject = "originsub";
        public const string FormatVersion = "sinewenvversion";
        public const string EncryptionAlgorithm = "sinewencalg";
        public const string EncryptionKeyId = "sinewenckeyid";
        public const string EncryptionVersion = "sinewencver";
        public const string Headers = "headers";
    }
}
