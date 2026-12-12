using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Sinew.Messaging;

/// <summary>
/// Maps between Sinew's envelope and what a broker message carries: its headers or properties, its native subject and correlation ID,
/// and its body. The default is <see cref="CloudEventsWireProfile"/>. Replace it for a route when the other side of the broker
/// expects a different shape (the <c>Sinew.Interop</c> package has a configurable plain-properties profile).
/// </summary>
/// <remarks>
/// A profile is a singleton that is called concurrently, so it must not keep per-message state. It does not touch the stored
/// envelope: the outbox always keeps the envelope in Sinew's own form, so changing a route's profile changes how rows are
/// sent from then on, including rows already staged.
/// </remarks>
public interface IWireProfile
{
    /// <summary>A short name for error messages and logs.</summary>
    string Name { get; }

    /// <summary>
    /// Checks at staging that <see cref="Write"/> can represent this message, so a message the profile cannot send is refused
    /// where the caller can handle it instead of blocking a relay shard later.
    /// </summary>
    /// <param name="header">The envelope that would be written.</param>
    /// <param name="payload">The encoded payload.</param>
    /// <returns><see langword="null"/> when the message can be written; otherwise what is wrong, in a sentence that says what to change.</returns>
    string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload);

    /// <summary>Maps an envelope and payload to what is sent. Called for a message <see cref="Validate"/> accepted.</summary>
    /// <param name="header">The envelope.</param>
    /// <param name="payload">The encoded payload.</param>
    /// <returns>The headers, body and native properties to send.</returns>
    WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload);

    /// <summary>Maps a received message to an envelope, a payload and a contract key. Expected failures are returned, never thrown.</summary>
    /// <param name="envelope">The raw message.</param>
    /// <param name="received">The mapped message when the method returns <see langword="true"/>.</param>
    /// <param name="failure">What is wrong when the method returns <see langword="false"/>. It never contains payload content.</param>
    /// <returns><see langword="true"/> when the message maps to a valid envelope.</returns>
    bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure);
}

/// <summary>What a profile writes for one message.</summary>
/// <param name="Headers">The headers or application properties.</param>
/// <param name="Payload">The body bytes.</param>
/// <param name="Subject">The broker native subject, or <see langword="null"/> to set none.</param>
/// <param name="CorrelationId">The broker native correlation ID, or <see langword="null"/> to set none.</param>
public sealed record WireOutput(
    IReadOnlyDictionary<string, string> Headers,
    ReadOnlyMemory<byte> Payload,
    string? Subject = null,
    string? CorrelationId = null);

/// <summary>What a profile read from one received message.</summary>
/// <param name="Header">The envelope. Its <see cref="EnvelopeHeader.Contract"/> is the key the contract allowlist resolves.</param>
/// <param name="Payload">The payload to decode, which can differ from the raw body (an empty-body marker is read as no bytes).</param>
public sealed record ReceivedWire(EnvelopeHeader Header, ReadOnlyMemory<byte> Payload);

/// <summary>The CloudEvents Kafka binary-mode profile: <c>ce_*</c> headers, <c>content-type</c>, and the payload unchanged. The default.</summary>
public sealed class CloudEventsWireProfile : IWireProfile
{
    private readonly EnvelopeLimits _limits;

    private CloudEventsWireProfile(EnvelopeLimits limits)
    {
        _limits = limits;
    }

    /// <summary>The instance with the <see cref="EnvelopeLimits.Default"/> limits.</summary>
    public static CloudEventsWireProfile Instance { get; } = new(EnvelopeLimits.Default);

    /// <summary>Creates a profile that applies other header size limits to received messages.</summary>
    /// <param name="limits">The limits.</param>
    /// <returns>A profile for <see cref="SinewMessagingBuilder.UseWireProfile(IWireProfile)"/> or <see cref="MessageConsumerOptions.WireProfile"/>.</returns>
    public static CloudEventsWireProfile Create(EnvelopeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return new CloudEventsWireProfile(limits);
    }

    /// <inheritdoc />
    public string Name => "cloudevents";

    /// <inheritdoc />
    public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(header);
        foreach (var name in header.Headers.Keys)
        {
            if (CloudEventsHeaders.ClashesWithAttribute(name))
            {
                return $"the propagated header '{name}' would replace an envelope attribute on the wire. Rename it: names starting with 'ce_' and 'content-type' are reserved.";
            }
        }

        return null;
    }

    /// <inheritdoc />
    public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(header);
        return new WireOutput(CloudEventsHeaders.Write(header), payload);
    }

    /// <inheritdoc />
    public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (CloudEventsHeaders.TryRead(envelope.Headers, _limits, out var header, out failure))
        {
            received = new ReceivedWire(header, envelope.Payload);
            return true;
        }

        received = null;
        return false;
    }
}

/// <summary>The wire profile of each route: one default and optional overrides by destination.</summary>
public sealed class WireProfiles
{
    private readonly Dictionary<string, IWireProfile> _byDestination;

    /// <summary>Creates the set.</summary>
    /// <param name="defaultProfile">Used for a destination without its own profile. Defaults to <see cref="CloudEventsWireProfile"/>.</param>
    /// <param name="byDestination">Profiles by logical destination, compared ordinally.</param>
    public WireProfiles(IWireProfile? defaultProfile = null, IReadOnlyDictionary<string, IWireProfile>? byDestination = null)
    {
        Default = defaultProfile ?? CloudEventsWireProfile.Instance;
        _byDestination = byDestination is null
            ? new Dictionary<string, IWireProfile>(StringComparer.Ordinal)
            : new Dictionary<string, IWireProfile>(byDestination, StringComparer.Ordinal);
    }

    /// <summary>The profile of a destination without its own.</summary>
    public IWireProfile Default { get; }

    /// <summary>The profile for a destination.</summary>
    /// <param name="destination">The logical destination.</param>
    /// <returns>The destination profile, or <see cref="Default"/>.</returns>
    public IWireProfile For(string destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return _byDestination.TryGetValue(destination, out var profile) ? profile : Default;
    }
}
