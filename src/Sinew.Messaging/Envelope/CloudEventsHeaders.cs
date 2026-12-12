using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Sinew.Messaging;

/// <summary>
/// Maps an <see cref="EnvelopeHeader"/> to broker headers and back using the CloudEvents Kafka binary-mode names:
/// attributes and extensions as <c>ce_*</c> headers, the media type as <c>content-type</c>, propagated headers as plain
/// headers. Other adapters translate these names to their own binding (for example <c>cloudEvents_</c> properties on AMQP).
/// </summary>
public static class CloudEventsHeaders
{
    private const string Prefix = "ce_";
    private const string ContentType = "content-type";

    // Broker-level headers that are not propagated application headers.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        ContentType, "traceparent", "tracestate", "baggage",
    };

    /// <summary>Maps an envelope to headers.</summary>
    /// <param name="header">The envelope.</param>
    /// <returns>A new dictionary with ordinal, case-sensitive keys.</returns>
    public static IReadOnlyDictionary<string, string> Write(EnvelopeHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Prefix + EnvelopeFormat.Attributes.Id] = header.Id,
            [Prefix + EnvelopeFormat.Attributes.Source] = header.Source,
            [Prefix + EnvelopeFormat.Attributes.SpecVersion] = "1.0",
            [Prefix + EnvelopeFormat.Attributes.Type] = header.Contract.Name,
            [Prefix + EnvelopeFormat.Attributes.Time] = EnvelopeFormat.FormatTime(header.Time),
            [Prefix + EnvelopeFormat.Attributes.DataSchema] = header.Contract.DataSchema,
            [Prefix + EnvelopeFormat.Attributes.FormatVersion] = EnvelopeFormat.VersionOf(header).ToString(CultureInfo.InvariantCulture),
            [ContentType] = header.ContentType,
        };

        AddOptional(headers, EnvelopeFormat.Attributes.Subject, header.Subject);
        AddOptional(headers, EnvelopeFormat.Attributes.CorrelationId, header.CorrelationId);
        AddOptional(headers, EnvelopeFormat.Attributes.CausationId, header.CausationId);
        AddOptional(headers, EnvelopeFormat.Attributes.BusinessKeyName, header.BusinessKey?.Name);
        AddOptional(headers, EnvelopeFormat.Attributes.BusinessKeyValue, header.BusinessKey?.Value);
        AddOptional(headers, EnvelopeFormat.Attributes.ClaimCheck, header.ClaimCheck);
        AddOptional(headers, EnvelopeFormat.Attributes.Tenant, header.Tenant);
        AddOptional(headers, EnvelopeFormat.Attributes.OrderingKey, header.OrderingKey);
        AddOptional(headers, EnvelopeFormat.Attributes.ExpiresAt, header.ExpiresAt is { } expires ? EnvelopeFormat.FormatTime(expires) : null);
        AddOptional(headers, EnvelopeFormat.Attributes.OriginSubject, header.OriginSubject);

        if (header.Encryption is { } encryption)
        {
            headers[Prefix + EnvelopeFormat.Attributes.EncryptionAlgorithm] = encryption.Algorithm;
            headers[Prefix + EnvelopeFormat.Attributes.EncryptionKeyId] = encryption.KeyId;
            headers[Prefix + EnvelopeFormat.Attributes.EncryptionVersion] = encryption.Version.ToString(CultureInfo.InvariantCulture);
        }

        foreach (var (name, value) in header.Headers)
        {
            if (!ClashesWithAttribute(name))
            {
                headers[name] = value;
            }
        }

        return headers;
    }

    /// <summary>Whether a propagated header would overwrite an envelope attribute on the wire, or be read back as one: <c>ce_*</c> and <c>content-type</c>, in any case.</summary>
    internal static bool ClashesWithAttribute(string name) =>
        name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || string.Equals(name, ContentType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses an envelope from received headers with the <see cref="EnvelopeLimits.Default"/> limits. Unknown <c>ce_</c> extensions and broker headers are ignored.</summary>
    /// <param name="headers">The raw headers of a received message.</param>
    /// <param name="header">The envelope when the method returns <see langword="true"/>.</param>
    /// <param name="error">What is wrong when the method returns <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the headers describe a valid envelope.</returns>
    public static bool TryRead(IReadOnlyDictionary<string, string> headers, [NotNullWhen(true)] out EnvelopeHeader? header, [NotNullWhen(false)] out string? error) =>
        TryRead(headers, EnvelopeLimits.Default, out header, out error);

    /// <summary>Parses an envelope from received headers. Unknown <c>ce_</c> extensions and broker headers are ignored.</summary>
    /// <param name="headers">The raw headers of a received message.</param>
    /// <param name="limits">The size limits. A message over a limit is refused; nothing is truncated.</param>
    /// <param name="header">The envelope when the method returns <see langword="true"/>.</param>
    /// <param name="error">What is wrong when the method returns <see langword="false"/>. It names no header, and it shows a value read from the message only when the value is at most 100 characters of printable ASCII.</param>
    /// <returns><see langword="true"/> when the headers describe a valid envelope.</returns>
    public static bool TryRead(IReadOnlyDictionary<string, string> headers, EnvelopeLimits limits, [NotNullWhen(true)] out EnvelopeHeader? header, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(limits);

        header = null;

        // The count is checked before anything is copied, so a message with a million headers costs one comparison.
        if (headers.Count > limits.MaxHeaderCount)
        {
            error = "The message has " + headers.Count.ToString(CultureInfo.InvariantCulture) + " headers; the limit is "
                + limits.MaxHeaderCount.ToString(CultureInfo.InvariantCulture) + ".";
            return false;
        }

        foreach (var (name, value) in headers)
        {
            if (name.Length > limits.MaxHeaderNameLength)
            {
                error = "A header name is " + name.Length.ToString(CultureInfo.InvariantCulture) + " characters; the limit is "
                    + limits.MaxHeaderNameLength.ToString(CultureInfo.InvariantCulture) + ".";
                return false;
            }

            if (value.Length > limits.MaxHeaderValueLength)
            {
                error = "A header value is " + value.Length.ToString(CultureInfo.InvariantCulture) + " characters; the limit is "
                    + limits.MaxHeaderValueLength.ToString(CultureInfo.InvariantCulture) + ".";
                return false;
            }
        }

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var propagated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in headers)
        {
            if (name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                attributes[name.Substring(Prefix.Length)] = value;
            }
            else if (string.Equals(name, ContentType, StringComparison.OrdinalIgnoreCase))
            {
                attributes[EnvelopeFormat.Attributes.DataContentType] = value;
            }
            else if (!Reserved.Contains(name))
            {
                propagated[name] = value;
            }
        }

        return EnvelopeFormat.TryBuild(attributes, propagated, out header, out error);
    }

    private static void AddOptional(Dictionary<string, string> headers, string attribute, string? value)
    {
        if (value is not null)
        {
            headers[Prefix + attribute] = value;
        }
    }
}
