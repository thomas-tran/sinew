using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="MessageSerializer"/>.</summary>
public sealed class MessageSerializerOptions
{
    /// <summary>The service name used in the envelope <c>source</c>, <c>/services/{ServiceName}</c>. Defaults to the entry assembly name.</summary>
    public string ServiceName { get; set; } = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "service";

    /// <summary>The largest payload a receiver accepts, in bytes. Larger payloads are rejected as <see cref="RejectReason.Oversize"/> before decoding.</summary>
    public int MaxPayloadBytes { get; set; } = 1024 * 1024;
}

/// <summary>Per-message context applied when a message is staged.</summary>
public sealed record StageOptions
{
    /// <summary>Uses this message ID instead of a new one. For callers that must record the ID before staging, such as a saga that stores its timeout message ID in the same write.</summary>
    public Guid? MessageId { get; init; }

    /// <summary>The business flow. Defaults to the new message's own ID (a new flow).</summary>
    public Guid? CorrelationId { get; init; }

    /// <summary>The ID of the message or request that caused this one.</summary>
    public Guid? CausationId { get; init; }

    /// <summary>The tenant, copied from the caller context.</summary>
    public string? Tenant { get; init; }

    /// <summary>The originating user subject, for audit.</summary>
    public string? OriginSubject { get; init; }

    /// <summary>Overrides the ordering key the contract selects.</summary>
    public string? OrderingKey { get; init; }

    /// <summary>The resolved topic.</summary>
    public string? Subject { get; init; }

    /// <summary>How long after the due time the message stays valid. Expiry counts from <see cref="DeliverAt"/>, so a message scheduled far ahead does not expire on arrival.</summary>
    public TimeSpan? ExpiresIn { get; init; }

    /// <summary>Delays the message until this time. Defaults to now.</summary>
    public DateTimeOffset? DeliverAt { get; init; }

    /// <summary>Propagated headers.</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

/// <summary>A message that has been encoded once and is ready to be stored and sent.</summary>
/// <param name="Header">The envelope.</param>
/// <param name="Payload">The encoded payload. Sent exactly as given.</param>
/// <param name="PayloadHash">The XxHash128 of <paramref name="Payload"/>.</param>
/// <param name="Destination">The logical transport destination.</param>
/// <param name="DueAt">When the relay may send it.</param>
public sealed record SerializedMessage(EnvelopeHeader Header, byte[] Payload, byte[] PayloadHash, string Destination, DateTimeOffset DueAt);

/// <summary>The outcome of <see cref="MessageSerializer.Deserialize"/>.</summary>
public readonly record struct DeserializeResult
{
    internal DeserializeResult(object message)
    {
        Message = message;
    }

    internal DeserializeResult(string reason, string detail)
    {
        Reason = reason;
        Detail = detail;
    }

    /// <summary>The decoded message when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public object? Message { get; }

    /// <summary>One of the <see cref="RejectReason"/> codes when decoding failed.</summary>
    public string? Reason { get; }

    /// <summary>A sentence that says what was wrong, without payload content.</summary>
    public string? Detail { get; }

    /// <summary><see langword="true"/> when <see cref="Message"/> is set.</summary>
    [MemberNotNullWhen(true, nameof(Message))]
    [MemberNotNullWhen(false, nameof(Reason))]
    public bool IsSuccess => Message is not null;
}

/// <summary>
/// Turns messages into stored envelopes and back. The receive side runs the checks in the order the design fixes: size,
/// contract allowlist, content type, expiry, then decode, so a hostile payload is never parsed as an unknown type.
/// </summary>
public sealed class MessageSerializer
{
    private readonly ContractRegistry _contracts;
    private readonly TimeProvider _time;
    private readonly string _source;
    private readonly int _maxPayloadBytes;

    /// <summary>Creates a serializer.</summary>
    /// <param name="contracts">The contract allowlist.</param>
    /// <param name="time">The clock for message IDs, staging time and expiry.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    public MessageSerializer(ContractRegistry contracts, TimeProvider time, MessageSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(contracts);
        ArgumentNullException.ThrowIfNull(time);
        options ??= new MessageSerializerOptions();
        _contracts = contracts;
        _time = time;
        _source = "/services/" + options.ServiceName;
        _maxPayloadBytes = options.MaxPayloadBytes;
    }

    /// <summary>Encodes a message once and builds its envelope.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context.</param>
    /// <returns>The envelope, payload bytes and payload hash.</returns>
    /// <exception cref="InvalidOperationException">The message type has no registered contract.</exception>
    public SerializedMessage Serialize<T>(T message, StageOptions? options = null)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(message);

        var type = message.GetType();
        if (!_contracts.TryGetByType(type, out var entry))
        {
            throw new InvalidOperationException(
                $"{type.FullName} has no registered contract, so it cannot be sent as a durable message. Register it with ContractRegistryBuilder.Add(wireName, version, typeInfo, destination).");
        }

        var now = Truncate(_time.GetUtcNow());
        var due = options?.DeliverAt is { } deliverAt ? Truncate(deliverAt) : now;
        var id = options?.MessageId ?? Guid.CreateVersion7(now);
        var payload = entry.Encode(message);

        var header = new EnvelopeHeader
        {
            Id = id,
            Source = _source,
            Contract = entry.Key,
            Time = now,
            ContentType = entry.ContentType,
            Subject = options?.Subject,
            CorrelationId = options?.CorrelationId ?? id,
            CausationId = options?.CausationId,
            Tenant = options?.Tenant,
            OrderingKey = options?.OrderingKey ?? entry.OrderingKeyOf(message),
            ExpiresAt = options?.ExpiresIn is { } expiresIn ? Truncate(due + expiresIn) : null,
            OriginSubject = options?.OriginSubject,
            Headers = options?.Headers is { Count: > 0 } headers ? new Dictionary<string, string>(headers) : new Dictionary<string, string>(),
        };

        return new SerializedMessage(header, payload, PayloadHash.Compute(payload), entry.Destination, due);
    }

    /// <summary>Checks and decodes a received payload. Expected failures are returned with a reason code, never thrown.</summary>
    /// <param name="header">The parsed envelope.</param>
    /// <param name="payload">The payload bytes exactly as received.</param>
    /// <returns>The message, or the reason it was refused.</returns>
    public DeserializeResult Deserialize(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(header);

        if (payload.Length > _maxPayloadBytes)
        {
            return new DeserializeResult(RejectReason.Oversize,
                $"The payload is {payload.Length} bytes; the receive limit is {_maxPayloadBytes}.");
        }

        if (!_contracts.TryResolve(header.Contract, out var entry))
        {
            return new DeserializeResult(RejectReason.UnknownContract,
                $"Contract '{header.Contract}' is not in the allowlist of this service.");
        }

        if (!string.Equals(entry.ContentType, header.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            return new DeserializeResult(RejectReason.UnsupportedContentType,
                $"Contract '{entry.Key}' is read as '{entry.ContentType}', not '{header.ContentType}'.");
        }

        if (header.ExpiresAt is { } expiresAt && expiresAt <= _time.GetUtcNow())
        {
            return new DeserializeResult(RejectReason.Expired, $"The message expired at {EnvelopeFormat.FormatTime(expiresAt)}.");
        }

        try
        {
            return new DeserializeResult(entry.Decode(payload));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return new DeserializeResult(RejectReason.DecodeFailed, $"The payload is not a valid '{entry.Key}': {ex.GetType().Name}.");
        }
    }

    private static DateTimeOffset Truncate(DateTimeOffset time) =>
        new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
}
