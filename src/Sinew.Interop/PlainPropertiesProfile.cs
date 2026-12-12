using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Sinew.Messaging;

namespace Sinew.Interop;

/// <summary>
/// A <see cref="IWireProfile"/> for brokers shared with systems that do not speak CloudEvents. Each envelope value is one plain
/// application property with a name you choose; the broker's native subject and correlation ID are written as well when
/// <see cref="PlainPropertiesOptions.WriteNativeProperties"/> is on. The message type is resolved from an ordered list of sources and a
/// conflict between sources is an error, so a message is never routed on a guess.
/// </summary>
/// <remarks>
/// The contract allowlist still decides: a message type that no registered contract names is rejected by the consumer. Everything
/// here is read from headers, never from the body. Nothing is reflected over, so the profile is trimming and Native AOT safe.
/// </remarks>
public sealed class PlainPropertiesProfile : IWireProfile
{
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const string EmptyObject = "{}";

    // Never copied to propagated headers on read: the consumer reads the trace context from the raw headers itself.
    private static readonly HashSet<string> TraceHeaders = new(StringComparer.OrdinalIgnoreCase) { "traceparent", "tracestate", "baggage" };

    private readonly PlainPropertiesOptions _o;
    private readonly TimeProvider _time;
    private readonly HashSet<string> _known;
    private readonly HashSet<string> _reserved;
    private readonly TypeSource[] _typeSources;
    private readonly string[] _businessKeyProperties;

    /// <summary>Creates the profile. The options are copied, so changing them afterwards has no effect.</summary>
    /// <param name="options">The settings.</param>
    /// <param name="time">The clock for a message that carries no time. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentException">A property name is empty or two settings use one name, or no type source is configured.</exception>
    public PlainPropertiesProfile(PlainPropertiesOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _o = options.Clone();
        _time = time ?? TimeProvider.System;
        _typeSources = [.. _o.TypeSources];
        _businessKeyProperties = [.. _o.BusinessKeyProperties];
        _known = Validate(_o, _typeSources, _businessKeyProperties, out _reserved);
    }

    /// <inheritdoc />
    public string Name => "plain-properties";

    /// <inheritdoc />
    public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(header);

        if (header.Encryption is not null)
        {
            return "The contract is encrypted, and this profile has nowhere to carry the key ID and scheme version a receiver needs. Send encrypted contracts on a route that uses the CloudEvents profile.";
        }

        if (header.ClaimCheck is not null && payload.Length > 0)
        {
            return "The message has a body and a claim check pointer. A message carries one or the other: stage it without a body, or without the pointer.";
        }

        if (header.Tenant is not null && _o.TenantProperty is null)
        {
            return "The message has a tenant, and no TenantProperty is configured, so the tenant would be dropped. Set PlainPropertiesOptions.TenantProperty, or stage without a tenant.";
        }

        if (header.BusinessKey is { } key && (_reserved.Contains(key.Name) || TraceHeaders.Contains(key.Name)))
        {
            return $"The business key is named '{key.Name}', which this profile already uses for another value. Give the key another name.";
        }

        return null;
    }

    /// <inheritdoc />
    public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(header);

        // Propagated headers go first so a configured property can never be overwritten by one of them.
        var properties = new Dictionary<string, string>(header.Headers, StringComparer.Ordinal)
        {
            [_o.MessageIdProperty] = header.Id,
            [_o.MessageTypeProperty] = header.Contract.Name,
            [_o.TimeProperty] = header.Time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture),
            [_o.ProducerProperty] = _o.ProducerName ?? header.Source,
        };

        Add(properties, _o.CorrelationIdProperty, header.CorrelationId);
        Add(properties, _o.CausationIdProperty, header.CausationId);
        Add(properties, _o.ContractVersionProperty, header.Contract.Version.ToString(CultureInfo.InvariantCulture));
        Add(properties, _o.TenantProperty, header.Tenant);
        Add(properties, _o.ClaimCheckProperty, header.ClaimCheck);
        foreach (var name in _businessKeyProperties)
        {
            properties.Remove(name);
        }

        if (header.BusinessKey is { } key)
        {
            properties[key.Name] = key.Value;
        }

        var body = payload.IsEmpty && _o.EmptyBodyAsObject ? System.Text.Encoding.UTF8.GetBytes(EmptyObject) : payload;
        return _o.WriteNativeProperties
            ? new WireOutput(properties, body, Subject: header.Contract.Name, CorrelationId: header.CorrelationId)
            : new WireOutput(properties, body);
    }

    /// <inheritdoc />
    public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        received = null;
        var headers = envelope.Headers;

        if (!WithinLimits(headers, _o.Limits, out failure) || !TryResolveType(envelope, out var typeName, out failure))
        {
            return false;
        }

        var version = 0;
        if (Get(headers, _o.ContractVersionProperty) is { } versionText
            && (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out version) || version < 1))
        {
            failure = $"The property '{_o.ContractVersionProperty}' is not a positive whole number.";
            return false;
        }

        var id = Get(headers, _o.MessageIdProperty) ?? envelope.NativeMessageId;
        if (id is null)
        {
            failure = $"The message has no message ID: property '{_o.MessageIdProperty}' is missing and the broker gave none.";
            return false;
        }

        if (!EnvelopeFormat.TryCheckId("message ID", id, out failure))
        {
            return false;
        }

        var correlation = Get(headers, _o.CorrelationIdProperty) ?? envelope.NativeCorrelationId;
        var causation = Get(headers, _o.CausationIdProperty);
        if (!CheckOptional("correlation ID", correlation, out failure) || !CheckOptional("causation ID", causation, out failure))
        {
            return false;
        }

        if (!TryReadTime(envelope, out var time, out failure))
        {
            return false;
        }

        if (!TryReadBusinessKey(headers, out var businessKey, out failure))
        {
            return false;
        }

        var header = new EnvelopeHeader
        {
            Id = id,
            Source = Get(headers, _o.ProducerProperty) ?? _o.UnknownProducer,
            Contract = new ContractKey(typeName, version),
            Time = time,
            ContentType = envelope.NativeContentType ?? _o.DefaultContentType,
            CorrelationId = correlation,
            CausationId = causation,
            BusinessKey = businessKey,
            ClaimCheck = Get(headers, _o.ClaimCheckProperty),
            Tenant = Get(headers, _o.TenantProperty),
            Headers = Propagated(headers),
        };

        var payload = _o.EmptyBodyAsObject && IsEmptyObject(envelope.Payload.Span) ? ReadOnlyMemory<byte>.Empty : envelope.Payload;
        received = new ReceivedWire(header, payload);
        failure = null;
        return true;
    }

    private static bool WithinLimits(IReadOnlyDictionary<string, string> headers, EnvelopeLimits limits, [NotNullWhen(false)] out string? failure)
    {
        if (headers.Count > limits.MaxHeaderCount)
        {
            failure = string.Create(CultureInfo.InvariantCulture, $"The message has {headers.Count} headers; the limit is {limits.MaxHeaderCount}.");
            return false;
        }

        foreach (var (name, value) in headers)
        {
            if (name.Length > limits.MaxHeaderNameLength || value.Length > limits.MaxHeaderValueLength)
            {
                failure = string.Create(CultureInfo.InvariantCulture, $"A header name or value is longer than the limit ({limits.MaxHeaderNameLength} characters for a name, {limits.MaxHeaderValueLength} for a value).");
                return false;
            }
        }

        failure = null;
        return true;
    }

    private static string Shown(string value) =>
        value.Length <= 100 && value.All(c => c is >= ' ' and <= '~') ? "'" + value + "'" : string.Create(CultureInfo.InvariantCulture, $"(a value of {value.Length} characters that is not shown)");

    private bool TryResolveType(IncomingEnvelope envelope, out string typeName, [NotNullWhen(false)] out string? failure)
    {
        typeName = string.Empty;
        string? found = null;
        string? foundSource = null;
        foreach (var source in _typeSources)
        {
            var (value, label) = source switch
            {
                TypeSource.MessageTypeProperty => (Get(envelope.Headers, _o.MessageTypeProperty), "the property '" + _o.MessageTypeProperty + "'"),
                _ => (NonEmpty(envelope.NativeSubject), "the broker subject"),
            };

            if (value is null)
            {
                continue;
            }

            if (found is null)
            {
                found = value;
                foundSource = label;
            }
            else if (!string.Equals(found, value, StringComparison.Ordinal))
            {
                // The operator needs the two names to find the producer that is wrong. They come from the sender, so only short printable ones are shown.
                failure = $"The message names two different types: {Shown(found)} in {foundSource} and {Shown(value)} in {label}. "
                    + "Fix the producer, or remove one source from PlainPropertiesOptions.TypeSources.";
                return false;
            }
        }

        if (found is null)
        {
            failure = "The message does not say which message type it is: none of the configured type sources is present ("
                + string.Join(", ", _typeSources) + ").";
            return false;
        }

        typeName = found;
        failure = null;
        return true;
    }

    private bool TryReadTime(IncomingEnvelope envelope, out DateTimeOffset time, [NotNullWhen(false)] out string? failure)
    {
        failure = null;
        if (Get(envelope.Headers, _o.TimeProperty) is { } text)
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time))
            {
                return true;
            }

            failure = $"The property '{_o.TimeProperty}' is not a timestamp.";
            return false;
        }

        // A foreign message without a time is still deliverable: the broker's enqueue time, else now, is the best honest value.
        time = envelope.EnqueuedAt ?? _time.GetUtcNow();
        return true;
    }

    private bool TryReadBusinessKey(IReadOnlyDictionary<string, string> headers, out BusinessKey? key, [NotNullWhen(false)] out string? failure)
    {
        key = null;
        failure = null;
        foreach (var name in _businessKeyProperties)
        {
            if (Get(headers, name) is not { } value)
            {
                continue;
            }

            if (!EnvelopeFormat.TryCheckId("business key '" + name + "'", value, out failure) || !EnvelopeFormat.TryCheckId("business key name", name, out failure))
            {
                return false;
            }

            key = new BusinessKey(name, value);
            return true;
        }

        return true;
    }

    private Dictionary<string, string> Propagated(IReadOnlyDictionary<string, string> headers)
    {
        var propagated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in headers)
        {
            if (!_known.Contains(name) && !TraceHeaders.Contains(name))
            {
                propagated[name] = value;
            }
        }

        return propagated;
    }

    private static bool CheckOptional(string subject, string? value, [NotNullWhen(false)] out string? failure)
    {
        failure = null;
        return value is null || EnvelopeFormat.TryCheckId(subject, value, out failure);
    }

    private static bool IsEmptyObject(ReadOnlySpan<byte> body)
    {
        var trimmed = TrimJsonWhitespace(body);
        return trimmed.Length >= 2 && trimmed[0] == (byte)'{' && trimmed[^1] == (byte)'}' && TrimJsonWhitespace(trimmed[1..^1]).IsEmpty;
    }

    private static ReadOnlySpan<byte> TrimJsonWhitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length;
        while (start < end && IsJsonWhitespace(span[start]))
        {
            start++;
        }

        while (end > start && IsJsonWhitespace(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }

    private static bool IsJsonWhitespace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static string? Get(IReadOnlyDictionary<string, string> headers, string? name) =>
        name is not null && headers.TryGetValue(name, out var value) ? NonEmpty(value) : null;

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // An absent value removes the name too, so a propagated header spelled like a configured property is not read back as that value.
    private static void Add(Dictionary<string, string> properties, string? name, string? value)
    {
        if (name is null)
        {
            return;
        }

        if (value is null)
        {
            properties.Remove(name);
        }
        else
        {
            properties[name] = value;
        }
    }

    private static HashSet<string> Validate(PlainPropertiesOptions o, TypeSource[] typeSources, string[] businessKeyProperties, out HashSet<string> reserved)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        void Claim(string setting, string? name, bool optional)
        {
            if (name is null && optional)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException($"PlainPropertiesOptions.{setting} is empty. Give the property a name" + (optional ? ", or leave it null to not use it." : "."), nameof(o));
            }

            if (!names.Add(name))
            {
                throw new ArgumentException($"PlainPropertiesOptions.{setting} uses the name '{name}', which another setting already uses. Each value needs its own property.", nameof(o));
            }
        }

        Claim(nameof(o.MessageIdProperty), o.MessageIdProperty, optional: false);
        Claim(nameof(o.MessageTypeProperty), o.MessageTypeProperty, optional: false);
        Claim(nameof(o.TimeProperty), o.TimeProperty, optional: false);
        Claim(nameof(o.ProducerProperty), o.ProducerProperty, optional: false);
        Claim(nameof(o.CorrelationIdProperty), o.CorrelationIdProperty, optional: false);
        Claim(nameof(o.CausationIdProperty), o.CausationIdProperty, optional: false);
        Claim(nameof(o.ClaimCheckProperty), o.ClaimCheckProperty, optional: false);
        Claim(nameof(o.ContractVersionProperty), o.ContractVersionProperty, optional: true);
        Claim(nameof(o.TenantProperty), o.TenantProperty, optional: true);
        reserved = [.. names];
        foreach (var name in businessKeyProperties)
        {
            Claim(nameof(o.BusinessKeyProperties), name, optional: false);
        }

        if (typeSources.Length == 0)
        {
            throw new ArgumentException("PlainPropertiesOptions.TypeSources is empty, so no message type could be resolved. Add at least one source.", nameof(o));
        }

        if (string.IsNullOrWhiteSpace(o.DefaultContentType) || string.IsNullOrWhiteSpace(o.UnknownProducer))
        {
            throw new ArgumentException("PlainPropertiesOptions.DefaultContentType and UnknownProducer must not be empty.", nameof(o));
        }

        return names;
    }
}
