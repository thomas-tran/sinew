using System;

namespace Sinew.Messaging;

/// <summary>
/// Size limits for the headers of a received message, checked before the envelope is built. A sender controls every header, so
/// without a limit of its own the parser would copy and hold whatever the transport let through. The defaults are far above what
/// Sinew writes (about 25 headers, values under a few hundred characters) and below what a broker accepts, so they refuse abuse and
/// not real traffic. Raise them only when you know a legitimate sender needs more.
/// </summary>
/// <remarks>
/// Lengths count UTF-16 code units (<see cref="string.Length"/>). Identifiers keep their own, stricter limit,
/// <see cref="EnvelopeFormat.MaxIdLength"/>. The limits apply to messages read from a transport. Nothing stops a Sinew sender from
/// staging a larger header: the receiver quarantines that message as <see cref="RejectReason.InvalidEnvelope"/>. The worst-case
/// size of the headers a receiver accepts is <c>MaxHeaderCount * (MaxHeaderNameLength + MaxHeaderValueLength)</c>.
/// </remarks>
public sealed class EnvelopeLimits
{
    private readonly int _maxHeaderCount = 256;
    private readonly int _maxHeaderNameLength = 256;
    private readonly int _maxHeaderValueLength = 8192;

    /// <summary>The limits used when none are given.</summary>
    public static EnvelopeLimits Default { get; } = new();

    /// <summary>The most headers one message may carry, envelope attributes and propagated headers together. Default 256.</summary>
    public int MaxHeaderCount
    {
        get => _maxHeaderCount;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxHeaderCount = value;
        }
    }

    /// <summary>The longest header name. Default 256.</summary>
    public int MaxHeaderNameLength
    {
        get => _maxHeaderNameLength;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxHeaderNameLength = value;
        }
    }

    /// <summary>The longest header value, for an envelope attribute or a propagated header. Default 8192.</summary>
    public int MaxHeaderValueLength
    {
        get => _maxHeaderValueLength;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxHeaderValueLength = value;
        }
    }
}
