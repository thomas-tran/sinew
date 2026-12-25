using System;
using System.Collections.Generic;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="SinewMessagingBuilder.UseClaimCheck"/>.</summary>
public sealed class ClaimCheckOptions
{
    private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);

    /// <summary>
    /// The largest payload that travels in the message, in bytes. A larger one goes to the store. Default <see langword="null"/>: only a
    /// payload the transport could not carry, which is <see cref="TransportCapabilities.MaxMessageBytes"/> less 16 KiB kept for headers.
    /// A value above that is lowered to it. Not negative.
    /// </summary>
    public int? Threshold { get; set; }

    internal IReadOnlySet<string> Excluded => _excluded;

    /// <summary>
    /// Never stores the payloads of a destination, whatever their size. For a destination read by a system that is not Sinew and so could
    /// not follow the reference: a payload that is too large then fails to send, where the reader would have found an empty message.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="SinewMessagingBuilder.AddContract{T}"/>.</param>
    /// <returns>These options.</returns>
    public ClaimCheckOptions Exclude(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _excluded.Add(destination);
        return this;
    }

    internal void Validate()
    {
        if (Threshold is { } threshold)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(threshold, nameof(Threshold));
        }
    }
}
