using System;
using System.Collections.Generic;
using System.Linq;

namespace Sinew.Messaging;

/// <summary>
/// The logical envelope of a durable message: CloudEvents 1.0 attributes plus Sinew extensions. The payload is not part of
/// the header; it travels as bytes that are produced once and never re-serialized.
/// </summary>
public sealed record EnvelopeHeader
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    /// <summary>
    /// The message ID: an opaque string of 1 to <see cref="EnvelopeFormat.MaxIdLength"/> characters. Staging assigns the text of a UUIDv7
    /// unless the caller chose an ID (<see cref="StageOptions.MessageId"/>). Never regenerated, so a resend carries the same ID.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>The producing service, <c>/services/{ServiceName}</c>.</summary>
    public required string Source { get; init; }

    /// <summary>The wire name and contract version.</summary>
    public required ContractKey Contract { get; init; }

    /// <summary>Staging time in UTC at millisecond precision, from the <see cref="TimeProvider"/> in use.</summary>
    public required DateTimeOffset Time { get; init; }

    /// <summary>The codec's media type, for example <c>application/json</c>.</summary>
    public required string ContentType { get; init; }

    /// <summary>The resolved topic, when the message has one.</summary>
    public string? Subject { get; init; }

    /// <summary>The business flow this message belongs to: an opaque string with the limits of <see cref="Id"/>. Copied from the message that caused it, or the message's own ID for a new flow.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The ID of the message or request that caused this one. An opaque string with the limits of <see cref="Id"/>.</summary>
    public string? CausationId { get; init; }

    /// <summary>The business key, or <see langword="null"/>. Copied from a handled message to the messages its handler stages.</summary>
    public BusinessKey? BusinessKey { get; init; }

    /// <summary>
    /// A pointer to a body stored outside the broker (a claim check), or <see langword="null"/>. Sinew carries and exposes it and never
    /// resolves it: a handler that needs the body follows the pointer. Payloads that Sinew itself stores outside the broker
    /// (<see cref="SinewMessagingBuilder.UseClaimCheck"/>) do not use this value.
    /// </summary>
    public string? ClaimCheck { get; init; }

    /// <summary>The tenant from the caller context. The receiver validates it.</summary>
    public string? Tenant { get; init; }

    /// <summary>The ordering key. Messages with the same key are sent in staging order.</summary>
    public string? OrderingKey { get; init; }

    /// <summary>The absolute expiry. A receiver rejects an expired message instead of handling it.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The originating user, for consumer audit only. Never an access decision input.</summary>
    public string? OriginSubject { get; init; }

    /// <summary>How the payload is encrypted, or <see langword="null"/> when it is plaintext. Set by the serializer for contracts registered with encryption; it selects the key and the scheme on receive.</summary>
    public PayloadEncryption? Encryption { get; init; }

    /// <summary>Allowlisted propagated headers. Names are lowercase; they travel next to the envelope.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = NoHeaders;

    /// <inheritdoc />
    public bool Equals(EnvelopeHeader? other)
    {
        if (other is null)
        {
            return false;
        }

        return Id == other.Id
            && Source == other.Source
            && Contract == other.Contract
            && Time == other.Time
            && ContentType == other.ContentType
            && Subject == other.Subject
            && CorrelationId == other.CorrelationId
            && CausationId == other.CausationId
            && BusinessKey == other.BusinessKey
            && ClaimCheck == other.ClaimCheck
            && Tenant == other.Tenant
            && OrderingKey == other.OrderingKey
            && ExpiresAt == other.ExpiresAt
            && OriginSubject == other.OriginSubject
            && Encryption == other.Encryption
            && Headers.Count == other.Headers.Count
            && Headers.All(h => other.Headers.TryGetValue(h.Key, out var v) && v == h.Value);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        // Identity fields only: equal headers always agree on them, and hashing the dictionary would cost more than it separates.
        return HashCode.Combine(Id, Contract, Time, Tenant, OrderingKey);
    }
}
