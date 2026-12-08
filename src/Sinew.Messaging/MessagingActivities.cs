using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// The spans of the messaging path and the W3C trace context that links them. A message carries the context of the span that staged
/// it in the <c>traceparent</c> and <c>tracestate</c> propagated headers of its envelope, so the relay span links to it and the
/// consumer span continues it, with no change to the envelope format. Nothing is created while no listener is attached, but a
/// caller's current span is still carried, so a trace started elsewhere (an HTTP request) is not cut by a missing Sinew listener.
/// </summary>
internal static class MessagingActivities
{
    public const string TraceParent = "traceparent";
    public const string TraceState = "tracestate";
    public const string Baggage = "baggage";

    // W3C Baggage: at most 8192 bytes. Members beyond it are dropped, not truncated mid-member.
    private const int MaxBaggageChars = 8192;

    private static ActivitySource Source => SinewTelemetry.ActivitySource;

    /// <summary>Starts the span of staging a message. <see langword="null"/> without a listener.</summary>
    public static Activity? StartCreate(string destination, EnvelopeHeader header)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var activity = Source.StartActivity("create " + destination, ActivityKind.Producer);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "create");
            activity.SetTag("messaging.destination.name", destination);
            SetMessageTags(activity, header);
        }

        return activity;
    }

    /// <summary>Starts the span of a direct publish: encoding, the wire profile and the send in one span. <see langword="null"/> without a listener.</summary>
    public static Activity? StartPublish(string destination, EnvelopeHeader header)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var activity = Source.StartActivity("publish " + destination, ActivityKind.Producer);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "publish");
            activity.SetTag("messaging.destination.name", destination);
            SetMessageTags(activity, header);
        }

        return activity;
    }

    /// <summary>
    /// Returns the header with the trace context of <paramref name="create"/>, or of the current activity when Sinew has no span, added
    /// to its propagated headers. A <c>traceparent</c> the caller set is kept.
    /// </summary>
    public static EnvelopeHeader WithTraceContext(EnvelopeHeader header, Activity? create)
    {
        var source = create ?? Activity.Current;
        if (source is null || source.IdFormat != ActivityIdFormat.W3C || source.Id is not { } traceParent || header.Headers.ContainsKey(TraceParent))
        {
            return header;
        }

        var headers = new Dictionary<string, string>(header.Headers, StringComparer.Ordinal) { [TraceParent] = traceParent };
        if (!string.IsNullOrEmpty(source.TraceStateString))
        {
            headers[TraceState] = source.TraceStateString;
        }

        return header with { Headers = headers };
    }

    /// <summary>Starts the span of one relay send to a destination, linked to the span that staged each message. <see langword="null"/> without a listener.</summary>
    public static Activity? StartSend(string destination, IReadOnlyList<IReadOnlyDictionary<string, string>> storedHeaders)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        // The links come from the stored envelope, not the wire headers: a profile or TraceContextOptions may have renamed the property.
        var links = new List<ActivityLink>(storedHeaders.Count);
        foreach (var headers in storedHeaders)
        {
            if (TryParse(headers, out var context))
            {
                links.Add(new ActivityLink(context));
            }
        }

        var activity = Source.StartActivity("send " + destination, ActivityKind.Producer, default(ActivityContext), links: links);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "send");
            activity.SetTag("messaging.destination.name", destination);
            activity.SetTag("messaging.batch.message_count", storedHeaders.Count);
        }

        return activity;
    }

    /// <summary>Starts the span of handling a delivered message as a child of the span that staged it. <see langword="null"/> without a listener.</summary>
    public static Activity? StartProcess(string consumer, IReadOnlyDictionary<string, string> headers, EnvelopeHeader header, int deliveryCount, bool restoreBaggage = false)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        // A message without a context starts a trace of its own: the consumer must not join whatever span the receiver loop happens to run in.
        // A profile that renames the trace properties hands the context over in the envelope's propagated headers, because only the profile knows the name.
        var parent = TryParse(headers, out var context) || TryParse(header.Headers, out context) ? context : default;
        var activity = Source.StartActivity("process " + header.Contract.Name, ActivityKind.Consumer, parent);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "process");
            activity.SetTag("messaging.consumer.group.name", consumer);
            activity.SetTag("sinew.attempt", deliveryCount);
            SetMessageTags(activity, header);
            if (restoreBaggage && (headers.TryGetValue(Baggage, out var baggage) || header.Headers.TryGetValue(Baggage, out baggage)))
            {
                RestoreBaggage(activity, baggage);
            }
        }

        return activity;
    }

    /// <summary>
    /// Starts the one span of handling a batch. It is not a child of any message's span: a batch has many producers, so it starts a
    /// trace of its own and links to the span that staged each message. <see langword="null"/> without a listener.
    /// </summary>
    public static Activity? StartProcessBatch(string consumer, string contractName, int count, IReadOnlyList<(IReadOnlyDictionary<string, string> Wire, EnvelopeHeader Header)> messages)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var links = new List<ActivityLink>(messages.Count);
        foreach (var (wire, header) in messages)
        {
            if (TryParse(wire, out var context) || TryParse(header.Headers, out context))
            {
                links.Add(new ActivityLink(context));
            }
        }

        var activity = Source.StartActivity("process " + contractName, ActivityKind.Consumer, default(ActivityContext), links: links);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "process");
            activity.SetTag("messaging.consumer.group.name", consumer);
            activity.SetTag("messaging.batch.message_count", count);
        }

        return activity;
    }

    /// <summary>
    /// Starts the span of one saga step, a child of the process span of the message it handles. One span per attempt: a concurrency
    /// conflict ends the span with outcome <c>conflict</c> and the retry starts another. <see langword="null"/> without a listener.
    /// </summary>
    public static Activity? StartSaga(string saga, string correlationId, bool isTimeout, int attempt)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var activity = Source.StartActivity("saga " + saga, ActivityKind.Internal);
        if (activity is not null)
        {
            activity.SetTag("sinew.saga", saga);
            activity.SetTag("sinew.saga.correlation_id", correlationId);
            activity.SetTag("sinew.saga.trigger", isTimeout ? "timeout" : "message");
            activity.SetTag("sinew.attempt", attempt + 1);
        }

        return activity;
    }

    /// <summary>The baggage of the current activity as a W3C <c>baggage</c> header value, or <see langword="null"/> when there is none.</summary>
    public static string? CurrentBaggage()
    {
        if (Activity.Current is not { } current)
        {
            return null;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var (key, value) in current.Baggage)
        {
            if (string.IsNullOrEmpty(key) || value is null)
            {
                continue;
            }

            var member = Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(value);
            if (builder.Length + member.Length + 1 > MaxBaggageChars)
            {
                break;
            }

            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(member);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    // A malformed member is skipped: baggage is advisory and must never fail a delivery. Member properties (after a semicolon) are dropped.
    private static void RestoreBaggage(Activity activity, string header)
    {
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var member = part.Split(';', 2)[0];
            var equals = member.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            try
            {
                activity.AddBaggage(Uri.UnescapeDataString(member[..equals].Trim()), Uri.UnescapeDataString(member[(equals + 1)..].Trim()));
            }
            catch (UriFormatException)
            {
                // Skipped, as above.
            }
        }
    }

    // Span tags may carry identifiers that a metric tag must not (unbounded cardinality): a trace is looked up by them. The business key
    // value is whatever the application chose, so an application that keys by personal data should key by an opaque ID instead.
    private static void SetMessageTags(Activity activity, EnvelopeHeader header)
    {
        activity.SetTag("messaging.message.id", header.Id);
        activity.SetTag("sinew.producer", header.Source);
        if (header.CorrelationId is { } correlation)
        {
            activity.SetTag("messaging.message.conversation_id", correlation);
        }

        if (header.BusinessKey is { } businessKey)
        {
            activity.SetTag("sinew.business_key.name", businessKey.Name);
            activity.SetTag("sinew.business_key.value", businessKey.Value);
        }
    }

    private static bool TryParse(IReadOnlyDictionary<string, string> headers, out ActivityContext context)
    {
        if (headers.TryGetValue(TraceParent, out var traceParent))
        {
            headers.TryGetValue(TraceState, out var traceState);
            return ActivityContext.TryParse(traceParent, traceState, isRemote: true, out context);
        }

        context = default;
        return false;
    }
}

/// <summary>
/// Lets a transport adapter put the broker call that settles a message into the message's trace. The consumer decides how to settle
/// and returns; the adapter makes the call, after the consumer's span has ended, so the span is started here from the message's
/// propagated trace context and shares its trace with the publish and process spans.
/// </summary>
public static class TransportActivities
{
    /// <summary>Starts the span of settling one message with the broker. <see langword="null"/> while no listener is attached.</summary>
    /// <param name="destination">The queue or subscription name the message came from.</param>
    /// <param name="headers">The headers of the delivered message, which carry the <c>traceparent</c>.</param>
    /// <param name="kind">How the message is settled.</param>
    /// <returns>The span, to dispose when the broker call returns, or <see langword="null"/>.</returns>
    public static Activity? StartSettle(string destination, IReadOnlyDictionary<string, string> headers, SettlementKind kind)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (!SinewTelemetry.ActivitySource.HasListeners())
        {
            return null;
        }

        var parent = default(ActivityContext);
        if (headers.TryGetValue(MessagingActivities.TraceParent, out var traceParent))
        {
            headers.TryGetValue(MessagingActivities.TraceState, out var traceState);
            ActivityContext.TryParse(traceParent, traceState, isRemote: true, out parent);
        }

        var activity = SinewTelemetry.ActivitySource.StartActivity("settle " + destination, ActivityKind.Client, parent);
        if (activity is not null)
        {
            activity.SetTag("messaging.operation.type", "settle");
            activity.SetTag("messaging.destination.name", destination);
            activity.SetTag("sinew.settlement", kind.ToString().ToLowerInvariant());
        }

        return activity;
    }
}
