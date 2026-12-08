using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Sinew.Messaging;

/// <summary>
/// Names the broker properties that carry the W3C trace context: <c>traceparent</c> and <c>tracestate</c> by default. Change them when
/// the other side of the broker expects the context elsewhere, for example <c>Diagnostic-Id</c>, which the Azure Service Bus client uses
/// for the same value. Set with <c>SinewMessagingBuilder.ConfigureTraceContext</c>.
/// </summary>
/// <remarks>
/// Only the property name on the wire changes. The outbox keeps the context under <c>traceparent</c>, so rows staged before a rename are
/// still sent with the new name, and the receiving side reads the new name back. The names apply to every route, whatever its wire profile.
/// </remarks>
public sealed class TraceContextOptions
{
    internal const string DefaultTraceParent = "traceparent";
    internal const string DefaultTraceState = "tracestate";

    /// <summary>The property that holds the trace parent. Default <c>traceparent</c>.</summary>
    public string TraceParentProperty { get; set; } = DefaultTraceParent;

    /// <summary>The property that holds the trace state, or <see langword="null"/> to neither send nor read it. Default <c>tracestate</c>.</summary>
    public string? TraceStateProperty { get; set; } = DefaultTraceState;

    /// <summary>
    /// Carries the W3C <c>baggage</c> of the current <see cref="System.Diagnostics.Activity"/> in the message, and restores it on
    /// the consumer span, so a handler sees the baggage of the request that staged the message. Baggage is application data that
    /// crosses the broker to every consumer, whoever they are: set it only for values safe to hand to all of them. At most 8 KiB is
    /// sent; members beyond that are dropped. Default <see langword="false"/>.
    /// </summary>
    public bool PropagateBaggage { get; set; }

    internal bool IsDefault =>
        string.Equals(TraceParentProperty, DefaultTraceParent, StringComparison.Ordinal)
        && string.Equals(TraceStateProperty, DefaultTraceState, StringComparison.Ordinal);

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(TraceParentProperty, nameof(TraceParentProperty));
        if (TraceStateProperty is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(TraceStateProperty, nameof(TraceStateProperty));
            if (string.Equals(TraceParentProperty, TraceStateProperty, StringComparison.Ordinal))
            {
                throw new ArgumentException("TraceParentProperty and TraceStateProperty are both '" + TraceParentProperty + "'. The trace state would overwrite the trace parent: give them different names, or set TraceStateProperty to null.", nameof(TraceStateProperty));
            }
        }
    }
}

/// <summary>
/// Renames the trace context properties around another profile, so the choice of name is independent of the choice of profile. The
/// envelope and the outbox always use <c>traceparent</c> and <c>tracestate</c>; only what the broker sees changes.
/// </summary>
internal sealed class TraceContextProfile(IWireProfile inner, TraceContextOptions options) : IWireProfile
{
    private readonly string _parent = options.TraceParentProperty;
    private readonly string? _state = options.TraceStateProperty;

    public string Name => inner.Name;

    public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        if (inner.Validate(header, payload) is { } problem)
        {
            return problem;
        }

        // A second writer of the same name would be overwritten or would overwrite the trace context, and the relay would not notice.
        // Staging is where the caller can still change it, so the check writes the message once and looks for the name.
        var written = inner.Write(header, payload).Headers;
        foreach (var name in Names())
        {
            if (written.ContainsKey(name))
            {
                return $"The property '{name}' is where trace context is sent (TraceContextOptions), and this message already writes it for another value. Rename that property or header, or choose another name in ConfigureTraceContext.";
            }
        }

        return null;
    }

    public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload)
    {
        var output = inner.Write(header, payload);
        var headers = new Dictionary<string, string>(output.Headers.Count, StringComparer.Ordinal);
        foreach (var (name, value) in output.Headers)
        {
            if (string.Equals(name, TraceContextOptions.DefaultTraceParent, StringComparison.Ordinal))
            {
                headers[_parent] = value;
            }
            else if (string.Equals(name, TraceContextOptions.DefaultTraceState, StringComparison.Ordinal))
            {
                if (_state is not null)
                {
                    headers[_state] = value;
                }
            }
            else
            {
                headers[name] = value;
            }
        }

        return output with { Headers = headers };
    }

    public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!inner.TryRead(envelope, out received, out failure))
        {
            return false;
        }

        // The inner profile saw the context under a name it does not know and kept it as a propagated header. Move it to the standard
        // names, which the consumer span reads, so the configured name never leaks into the handler's envelope.
        var headers = new Dictionary<string, string>(received.Header.Headers, StringComparer.Ordinal);
        headers.Remove(_parent);
        if (_state is not null)
        {
            headers.Remove(_state);
        }

        if (envelope.Headers.TryGetValue(_parent, out var parent) && parent.Length > 0)
        {
            headers[TraceContextOptions.DefaultTraceParent] = parent;
        }

        if (_state is not null && envelope.Headers.TryGetValue(_state, out var state) && state.Length > 0)
        {
            headers[TraceContextOptions.DefaultTraceState] = state;
        }

        received = received with { Header = received.Header with { Headers = headers } };
        return true;
    }

    private IEnumerable<string> Names()
    {
        yield return _parent;
        if (_state is not null)
        {
            yield return _state;
        }
    }
}
