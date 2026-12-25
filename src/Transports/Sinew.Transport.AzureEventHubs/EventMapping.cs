using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Azure.Messaging.EventHubs;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>How a received event becomes a Sinew envelope.</summary>
internal static class EventMapping
{
    /// <summary>Headers with this prefix are refused on send and dropped on receipt: they are the transports' own.</summary>
    public const string ReservedPrefix = "sinew.";

    /// <summary>False, with the reason, for an event that cannot be read as a message. Any publisher can write such an event, so it never throws.</summary>
    public static bool TryToEnvelope(EventData data, string partition, int deliveryCount, IReceivedMessage received, out IncomingEnvelope? envelope, out string problem)
    {
        envelope = null;
        try
        {
            var message = data.GetRawAmqpMessage();
            if (!message.Body.TryGetData(out var sections))
            {
                problem = $"its body is an AMQP {message.Body.BodyType} section, not bytes";
                return false;
            }

            envelope = new IncomingEnvelope
            {
                Headers = ReadHeaders(data.Properties),
                Payload = Join(sections!.ToArray()),
                Partition = partition,
                Offset = data.SequenceNumber,
                DeliveryCount = deliveryCount,
                EnqueuedAt = data.EnqueuedTime == default ? null : data.EnqueuedTime,
                NativeMessageId = data.MessageId,
                NativeCorrelationId = data.CorrelationId,
                NativeSubject = message.Properties.Subject,
                NativeContentType = data.ContentType,
                Received = received,
            };
            problem = string.Empty;
            return true;
        }
#pragma warning disable CA1031 // Whatever the publisher put in the event, an exception here would end the partition for good, at the same event each time.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            problem = "reading it failed with " + ex.GetType().Name;
            return false;
        }
    }

    private static ReadOnlyMemory<byte> Join(ReadOnlyMemory<byte>[] sections)
    {
        if (sections.Length == 1)
        {
            return sections[0];
        }

        var joined = new byte[sections.Sum(s => s.Length)];
        var at = 0;
        foreach (var section in sections)
        {
            section.CopyTo(joined.AsMemory(at));
            at += section.Length;
        }

        return joined;
    }

    private static Dictionary<string, string> ReadHeaders(IDictionary<string, object> properties)
    {
        var headers = new Dictionary<string, string>(properties.Count, StringComparer.Ordinal);
        foreach (var (name, value) in properties)
        {
            if (!name.StartsWith(ReservedPrefix, StringComparison.Ordinal) && ToText(value) is { } text)
            {
                headers[name] = text;
            }
        }

        return headers;
    }

    // Null for a value with no text of its own (bytes, lists, maps): its type name would look like a header value.
    // AMQP timestamps are UTC, so a DateTime of unspecified kind is taken as UTC rather than shifted by the machine zone.
    private static string? ToText(object? value) => value switch
    {
        string text => text,
        bool flag => flag.ToString(),
        char character => character.ToString(),
        Uri uri => uri.ToString(),
        DateTime time => (time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };
}
