using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="MessageSerializer"/>.</summary>
public sealed class MessageSerializerOptions
{
    /// <summary>The service name used in the envelope <c>source</c>, <c>/services/{ServiceName}</c>. Defaults to the entry assembly name.</summary>
    public string ServiceName { get; set; } = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "service";

    // Set from TraceContextOptions.PropagateBaggage by the builder; a serializer built by hand does not propagate baggage.
    internal bool PropagateBaggage { get; set; }

    /// <summary>The largest payload a receiver accepts, in bytes. Larger payloads are rejected as <see cref="RejectReason.Oversize"/> before decoding. At least 1.</summary>
    public int MaxPayloadBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Supplies the keys for encrypted contracts. Required when any contract is encrypted. A service that only
    /// receives may also set it to read encrypted messages of contracts it did not mark encrypted.
    /// </summary>
    public IMessageKeyProvider? KeyProvider { get; set; }
}

/// <summary>Per-message context applied when a message is staged.</summary>
public sealed record StageOptions
{
    /// <summary>
    /// Uses this message ID instead of a new UUIDv7. For callers that derive the ID from the business (so a broker can detect a duplicate send)
    /// and for callers that must record the ID before staging, such as a saga that stores its timeout message ID in the same write. 1 to
    /// <see cref="EnvelopeFormat.MaxIdLength"/> characters without control characters; a longer value is refused, never truncated.
    /// </summary>
    public string? MessageId { get; init; }

    /// <summary>The business flow, an opaque string with the limits of <see cref="MessageId"/>. Defaults to the new message's own ID (a new flow).</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The ID of the message or request that caused this one. An opaque string with the limits of <see cref="MessageId"/>.</summary>
    public string? CausationId { get; init; }

    /// <summary>
    /// The business key. Overrides the key the message type declares with <see cref="BusinessKeyAttribute"/>, which in turn overrides the key
    /// inherited from a handled message.
    /// </summary>
    public BusinessKey? BusinessKey { get; init; }

    /// <summary>A pointer to a body stored outside the broker. Sinew carries it and never resolves it; see <see cref="EnvelopeHeader.ClaimCheck"/>.</summary>
    public string? ClaimCheck { get; init; }

    // The key a handler's message inherits from the message being handled. Separate from BusinessKey so that a key the staged message
    // declares for itself wins over the inherited one, while an explicit option wins over both.
    internal BusinessKey? InheritedBusinessKey { get; init; }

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
public sealed record SerializedMessage(EnvelopeHeader Header, ReadOnlyMemory<byte> Payload, ReadOnlyMemory<byte> PayloadHash, string Destination, DateTimeOffset DueAt);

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
    private readonly IMessageKeyProvider? _keys;
    private readonly bool _propagateBaggage;

    /// <summary>Creates a serializer.</summary>
    /// <param name="contracts">The contract allowlist.</param>
    /// <param name="time">The clock for message IDs, staging time and expiry.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    public MessageSerializer(ContractRegistry contracts, TimeProvider time, MessageSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(contracts);
        ArgumentNullException.ThrowIfNull(time);
        options ??= new MessageSerializerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPayloadBytes, 1, nameof(options.MaxPayloadBytes));
        _contracts = contracts;
        _time = time;
        _source = "/services/" + options.ServiceName;
        _maxPayloadBytes = options.MaxPayloadBytes;
        _keys = options.KeyProvider;
        _propagateBaggage = options.PropagateBaggage;

        if (contracts.FirstEncryptedContract is { } encrypted && _keys is null)
        {
            throw new InvalidOperationException(
                $"Contract '{encrypted}' is encrypted (encrypt: true, or [Encrypted] on its type) but there is no key provider. Set MessageSerializerOptions.KeyProvider, for example to a StaticMessageKeyProvider in tests.");
        }
    }

    /// <summary>Encodes a message once and builds its envelope.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context.</param>
    /// <returns>The envelope, payload bytes and payload hash.</returns>
    /// <exception cref="InvalidOperationException">The message type has no registered contract, or its contract is encrypted (use <see cref="SerializeAsync{T}"/>, because the key provider is asynchronous).</exception>
    public SerializedMessage Serialize<T>(T message, StageOptions? options = null)
        where T : notnull
    {
        var (entry, header, payload, due) = Prepare(message, options);
        if (entry.Encrypted)
        {
            throw new InvalidOperationException(
                $"Contract '{entry.Key}' is encrypted, and encryption calls the asynchronous key provider. Call SerializeAsync instead of Serialize.");
        }

        return new SerializedMessage(header, payload, PayloadHash.Compute(payload), entry.Destination, due);
    }

    /// <summary>
    /// Encodes a message once, encrypts the payload when its contract is encrypted, and builds the envelope. For a plaintext
    /// contract the result is the same as <see cref="Serialize{T}"/> and no provider is called.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The envelope, the payload bytes as they are stored and sent, and their hash. The hash covers the ciphertext of an encrypted message.</returns>
    /// <exception cref="InvalidOperationException">The message type has no registered contract, or the key provider named a current key it cannot resolve.</exception>
    public async ValueTask<SerializedMessage> SerializeAsync<T>(T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull
    {
        var (entry, header, payload, due) = Prepare(message, options);
        if (entry.Encrypted)
        {
            (header, payload) = await EncryptAsync(entry, header, payload, ct).ConfigureAwait(false);
        }

        return new SerializedMessage(header, payload, PayloadHash.Compute(payload), entry.Destination, due);
    }

    /// <summary>
    /// Refuses a message that could never be staged. It does not call the key provider, so a key vault that is down is not mistaken for a
    /// message that is wrong.
    /// </summary>
    /// <exception cref="InvalidOperationException">The message type has no registered contract, or this service does not own its name.</exception>
    internal void RequireStageable<T>(T message)
        where T : notnull => _ = Prepare(message, options: null);

    /// <summary>Whether this serializer can encode a message of the type: it has a contract that this service owns.</summary>
    internal bool CanSend(Type type) => _contracts.TryGetByType(type, out var entry) && !entry.InboundOnly;

    private (ContractEntry Entry, EnvelopeHeader Header, byte[] Payload, DateTimeOffset Due) Prepare<T>(T message, StageOptions? options)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(message);

        var type = message.GetType();
        if (!_contracts.TryGetByType(type, out var entry))
        {
            throw new InvalidOperationException(
                $"{type.FullName} has no registered contract, so it cannot be sent as a durable message. Register it with ContractRegistryBuilder.Add(wireName, version, typeInfo, destination).");
        }

        if (entry.InboundOnly)
        {
            throw new InvalidOperationException(
                $"Contract '{entry.Key}' is registered inbound-only: this service receives it and does not own its name, so it cannot send it. Register a contract with a name this service owns to send the message.");
        }

        var now = Truncate(_time.GetUtcNow());
        var due = options?.DeliverAt is { } deliverAt ? Truncate(deliverAt) : now;
        CheckIdentity(options);
        var id = options?.MessageId ?? Guid.CreateVersion7(now).ToString("D", CultureInfo.InvariantCulture);
        var businessKey = options?.BusinessKey ?? entry.BusinessKeyOf(message) ?? options?.InheritedBusinessKey;
        CheckBusinessKey(businessKey);
        var orderingKey = options?.OrderingKey ?? entry.OrderingKeyOf(message);
        CheckText("ordering key", orderingKey, nameof(StageOptions.OrderingKey));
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
            BusinessKey = businessKey,
            ClaimCheck = options?.ClaimCheck,
            Tenant = options?.Tenant,
            OrderingKey = orderingKey,
            ExpiresAt = options?.ExpiresIn is { } expiresIn ? Truncate(due + expiresIn) : null,
            OriginSubject = options?.OriginSubject,
            Headers = options?.Headers is { Count: > 0 } headers ? new Dictionary<string, string>(headers) : new Dictionary<string, string>(),
        };
        if (_propagateBaggage && MessagingActivities.CurrentBaggage() is { } baggage && !header.Headers.ContainsKey(MessagingActivities.Baggage))
        {
            ((Dictionary<string, string>)header.Headers)[MessagingActivities.Baggage] = baggage;
        }

        return (entry, header, payload, due);
    }

    // Staging is where a bad identifier is cheapest to refuse: nothing is stored yet, and the caller still holds the value.
    private static void CheckIdentity(StageOptions? options)
    {
        CheckId("message ID", options?.MessageId, nameof(StageOptions.MessageId));
        CheckId("correlation ID", options?.CorrelationId, nameof(StageOptions.CorrelationId));
        CheckId("causation ID", options?.CausationId, nameof(StageOptions.CausationId));
        CheckId("tenant", options?.Tenant, nameof(StageOptions.Tenant));
        CheckText("subject", options?.Subject, nameof(StageOptions.Subject));
    }

    private static void CheckBusinessKey(BusinessKey? key)
    {
        if (key is { } present)
        {
            CheckId("business key name", present.Name, nameof(StageOptions.BusinessKey));
            CheckId("business key value", present.Value, nameof(StageOptions.BusinessKey));
        }
    }

    private static void CheckId(string subject, string? value, string parameter)
    {
        if (value is not null && !IdRules.TryCheck(subject, value, out var error))
        {
            throw new ArgumentException(error, parameter);
        }
    }

    private static void CheckText(string subject, string? value, string parameter)
    {
        if (value is not null && !IdRules.TryCheckText(subject, value, out var error))
        {
            throw new ArgumentException(error, parameter);
        }
    }

    private async ValueTask<(EnvelopeHeader Header, byte[] Payload)> EncryptAsync(ContractEntry entry, EnvelopeHeader header, byte[] plaintext, CancellationToken ct)
    {
        // The constructor guarantees a provider whenever a contract is encrypted.
        var provider = _keys ?? throw new InvalidOperationException("No key provider is configured.");
        var keyId = await provider.GetCurrentKeyIdAsync(entry.Key, header.Tenant, ct).ConfigureAwait(false);
        var key = MessageKey.IsValidId(keyId) ? await provider.GetKeyAsync(keyId, ct).ConfigureAwait(false) : null;
        if (key is null || key.Id != keyId)
        {
            throw new InvalidOperationException(
                $"The key provider returned the current key ID '{(MessageKey.IsValidId(keyId) ? keyId : "(invalid)")}' for contract '{entry.Key}' but cannot resolve a key with that ID. The message was not staged. Fix the provider: the current key must resolve.");
        }

        var encryption = new PayloadEncryption(keyId, PayloadEncryption.AesGcm256, PayloadEncryption.CurrentVersion);
        var encrypted = header with { Encryption = encryption };
        var aad = PayloadAad.Build(encrypted.Id, entry.Key, encrypted.Tenant, encrypted.ExpiresAt, encryption);
        var sealedPayload = PayloadCipher.Encrypt(key.Material.Span, plaintext, aad);
        CryptographicOperations.ZeroMemory(plaintext);
        return (encrypted, sealedPayload);
    }

    /// <summary>
    /// Checks and decodes a received payload that is not encrypted. It cannot call the asynchronous key provider, so an
    /// encrypted message is refused with <see cref="RejectReason.DecryptFailed"/>; use <see cref="DeserializeAsync"/> to read
    /// both. Expected failures are returned with a reason code, never thrown.
    /// </summary>
    /// <param name="header">The parsed envelope.</param>
    /// <param name="payload">The payload bytes exactly as received.</param>
    /// <returns>The message, or the reason it was refused.</returns>
    public DeserializeResult Deserialize(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        if (!TryCheck(header, payload, out var entry, out var refusal))
        {
            return refusal;
        }

        if (header.Encryption is not null)
        {
            return new DeserializeResult(RejectReason.DecryptFailed,
                "The payload is encrypted and this overload does not decrypt. Call DeserializeAsync.");
        }

        return DecodePlaintext(header, entry, payload);
    }

    /// <summary>
    /// Checks, decrypts when the envelope says the payload is encrypted, and decodes a received payload. The checks run in the
    /// order size, contract allowlist, content type, expiry, then key and decryption, then decode, so a key is never requested
    /// for a message that would be refused anyway and nothing is parsed before it authenticates. Expected failures are returned
    /// with a reason code, never thrown; an exception from the key provider is not an expected failure and propagates, so the
    /// message is redelivered.
    /// </summary>
    /// <param name="header">The parsed envelope.</param>
    /// <param name="payload">The payload bytes exactly as received.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The message, or the reason it was refused. A refusal never contains payload content or key material.</returns>
    public async ValueTask<DeserializeResult> DeserializeAsync(EnvelopeHeader header, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (!TryCheck(header, payload, out var entry, out var refusal))
        {
            return refusal;
        }

        if (header.Encryption is not { } encryption)
        {
            return DecodePlaintext(header, entry, payload);
        }

        return await DecryptAndDecodeAsync(header, encryption, entry, payload, ct).ConfigureAwait(false);
    }

    private bool TryCheck(EnvelopeHeader header, ReadOnlyMemory<byte> payload, [NotNullWhen(true)] out ContractEntry? entry, out DeserializeResult refusal)
    {
        ArgumentNullException.ThrowIfNull(header);
        refusal = default;

        if (payload.Length > _maxPayloadBytes)
        {
            entry = null;
            refusal = new DeserializeResult(RejectReason.Oversize,
                $"The payload is {payload.Length} bytes; the receive limit is {_maxPayloadBytes}.");
            return false;
        }

        if (!_contracts.TryResolve(header.Contract, out entry))
        {
            refusal = new DeserializeResult(RejectReason.UnknownContract,
                $"Contract {WireText.Quote(header.Contract.ToString())} is not in the allowlist of this service.");
            return false;
        }

        if (!string.Equals(entry.ContentType, header.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            refusal = new DeserializeResult(RejectReason.UnsupportedContentType,
                $"Contract '{entry.Key}' is read as '{entry.ContentType}', not {WireText.Quote(header.ContentType)}.");
            return false;
        }

        if (header.ExpiresAt is { } expiresAt && expiresAt <= _time.GetUtcNow())
        {
            refusal = new DeserializeResult(RejectReason.Expired, $"The message expired at {EnvelopeFormat.FormatTime(expiresAt)}.");
            return false;
        }

        return true;
    }

    private static DeserializeResult DecodePlaintext(EnvelopeHeader header, ContractEntry entry, ReadOnlyMemory<byte> payload)
    {
        // The receiver's contract decides, not the sender's envelope: a plaintext message for a contract that promises
        // encryption is refused, so removing the encryption attributes cannot downgrade a message.
        if (entry.Encrypted)
        {
            return new DeserializeResult(RejectReason.EncryptionRequired,
                $"Contract '{entry.Key}' requires an encrypted payload and message {header.Id} is not encrypted.");
        }

        return Decode(entry, payload);
    }

    private async ValueTask<DeserializeResult> DecryptAndDecodeAsync(
        EnvelopeHeader header, PayloadEncryption encryption, ContractEntry entry, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        // The envelope reader enforces these, but a header can also be built in code, and ciphertext must never reach the decoder.
        if (encryption.Algorithm != PayloadEncryption.AesGcm256 || !PayloadEncryption.IsReadable(encryption.Version) || !MessageKey.IsValidId(encryption.KeyId))
        {
            return new DeserializeResult(RejectReason.InvalidEnvelope, "The envelope encryption attributes are not supported by this build.");
        }

        var key = _keys is null ? null : await _keys.GetKeyAsync(encryption.KeyId, ct).ConfigureAwait(false);
        if (key is null || key.Id != encryption.KeyId)
        {
            return new DeserializeResult(RejectReason.UnknownKey,
                _keys is null
                    ? $"Message {header.Id} is encrypted with key '{encryption.KeyId}' and this service has no key provider."
                    : $"Message {header.Id} is encrypted with key '{encryption.KeyId}', which the key provider does not know.");
        }

        var aad = PayloadAad.Build(header.Id, header.Contract, header.Tenant, header.ExpiresAt, encryption);
        if (!PayloadCipher.TryDecrypt(key.Material.Span, payload.Span, aad, out var plaintext))
        {
            return new DeserializeResult(RejectReason.DecryptFailed,
                $"The payload of message {header.Id} failed authentication: it was altered, encrypted with another key, or belongs to a different message.");
        }

        try
        {
            return Decode(entry, plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static DeserializeResult Decode(ContractEntry entry, ReadOnlyMemory<byte> payload)
    {
        try
        {
            return new DeserializeResult(entry.Decode(payload));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or FormatException or OverflowException)
        {
            // The argument, format and overflow cases are what a validating constructor or a converter throws for a bad value. They are
            // the payload's fault, so the message is refused instead of retried for ever.
            return new DeserializeResult(RejectReason.DecodeFailed, $"The payload is not a valid '{entry.Key}': {ex.GetType().Name}.");
        }
    }

    private static DateTimeOffset Truncate(DateTimeOffset time) =>
        new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
}
