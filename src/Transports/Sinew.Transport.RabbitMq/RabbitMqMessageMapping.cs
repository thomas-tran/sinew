using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq;

internal static class RabbitMqMessageMapping
{
    /// <summary>Headers with this prefix are refused on send, so a header cannot spoof the transport's own properties.</summary>
    public const string ReservedPrefix = "sinew.";

    /// <summary>On a copy made for a delayed retry: the message ID of the first delivery.</summary>
    public const string OriginMessageId = "sinew.origin-message-id";

    /// <summary>On a copy made for a delayed retry or a rejection: the routing key of the first delivery.</summary>
    public const string OriginRoutingKey = "sinew.origin-routing-key";

    /// <summary>On a copy made for a delayed retry: how many deliveries came before it, so the delivery count keeps growing.</summary>
    public const string Redeliveries = "sinew.redeliveries";

    public const string RejectReason = "sinew.reject-reason";

    public const string RejectDescription = "sinew.reject-description";

    public const string RejectPropertyPrefix = "sinew.reject.";

    private const string NativeDeliveryCount = "x-delivery-count";

    // The broker adds these to a message it has redelivered or dead-lettered; they are not the publisher's headers.
    private static readonly HashSet<string> BrokerHeaders = new(StringComparer.Ordinal)
    {
        NativeDeliveryCount, "x-death", "x-first-death-exchange", "x-first-death-queue", "x-first-death-reason",
        "x-last-death-exchange", "x-last-death-queue", "x-last-death-reason", "x-opt-deaths", "x-stream-offset",
        // Added by the client library to a message published with confirmation tracking.
        "x-dotnet-pub-seq-no",
    };

    public static BasicProperties ToProperties(OutgoingEnvelope envelope)
    {
        var headers = new Dictionary<string, object?>(envelope.Headers.Count, StringComparer.Ordinal);
        foreach (var (name, value) in envelope.Headers)
        {
            if (name.StartsWith(ReservedPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Message {envelope.MessageId} has a header named '{name}'. Names that start with '{ReservedPrefix}' are reserved for the RabbitMQ transport; rename the header.");
            }

            headers[name] = value;
        }

        return new BasicProperties
        {
            MessageId = envelope.MessageId,
            ContentType = envelope.ContentType,
            Type = envelope.Subject,
            CorrelationId = envelope.CorrelationId,
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers,
        };
    }

    /// <summary>The size the broker counts: the body, plus a bound on the properties.</summary>
    public static long EstimatedSize(OutgoingEnvelope envelope)
    {
        long size = envelope.Payload.Length + 512L;
        foreach (var (name, value) in envelope.Headers)
        {
            size += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value) + 8;
        }

        return size;
    }

    public static IncomingEnvelope ToEnvelope(BasicDeliverEventArgs delivery, IReceivedMessage received)
    {
        var properties = delivery.BasicProperties;
        var raw = properties.Headers;
        var origin = raw is not null && raw.TryGetValue(OriginMessageId, out var originValue) ? ToText(originValue) : null;
        return new IncomingEnvelope
        {
            Headers = ReadHeaders(raw),
            Payload = delivery.Body.ToArray(),
            DeliveryCount = TotalDeliveries(delivery),
            EnqueuedAt = properties.Timestamp.UnixTime > 0 && InDateRange(properties.Timestamp.UnixTime) ? DateTimeOffset.FromUnixTimeSeconds(properties.Timestamp.UnixTime) : null,
            NativeMessageId = origin ?? properties.MessageId,
            NativeCorrelationId = properties.CorrelationId,
            NativeSubject = properties.Type,
            NativeRoutingKey = RoutingKeyOf(delivery),
            NativeContentType = properties.ContentType,
            Received = received,
        };
    }

    // A retry copy comes back through the default exchange, addressed to its queue. On any other exchange the header is the publisher's own
    // (an MQTT user property, for example), and believing it would let a device pass as another one.
    private static string RoutingKeyOf(BasicDeliverEventArgs delivery) =>
        delivery.Exchange.Length == 0 && delivery.BasicProperties.Headers is { } headers && headers.TryGetValue(OriginRoutingKey, out var origin)
            ? ToText(origin)
            : delivery.RoutingKey;

    public static int TotalDeliveries(BasicDeliverEventArgs delivery)
    {
        var headers = delivery.BasicProperties.Headers;
        long before = 0;
        if (headers is not null && headers.TryGetValue(Redeliveries, out var prior) && TryLong(prior, out var priorCount) && priorCount > 0)
        {
            before = priorCount;
        }

        long redeliveries = 0;
        if (headers is not null && headers.TryGetValue(NativeDeliveryCount, out var native) && TryLong(native, out var nativeCount) && nativeCount > 0)
        {
            redeliveries = nativeCount;
        }
        else if (delivery.Redelivered)
        {
            // A classic queue does not count; a redelivered flag is all the broker gives.
            redeliveries = 1;
        }

        return (int)Math.Min(before + redeliveries + 1, int.MaxValue);
    }

    /// <summary>The properties of a copy of <paramref name="source"/> to publish again: the same message, with the transport's bookkeeping added.</summary>
    public static BasicProperties CopyForRepublish(IReadOnlyBasicProperties source, int deliveries, string? routingKey, IReadOnlyDictionary<string, object?>? extraHeaders = null)
    {
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (source.Headers is { } existing)
        {
            foreach (var (name, value) in existing)
            {
                if (!BrokerHeaders.Contains(name))
                {
                    headers[name] = value;
                }
            }
        }

        if (!headers.ContainsKey(OriginMessageId) && source.MessageId is { } id)
        {
            headers[OriginMessageId] = id;
        }

        headers[OriginRoutingKey] = routingKey;
        headers[Redeliveries] = deliveries;
        if (extraHeaders is not null)
        {
            foreach (var (name, value) in extraHeaders)
            {
                headers[name] = value;
            }
        }

        return new BasicProperties
        {
            MessageId = source.MessageId,
            ContentType = source.ContentType,
            Type = source.Type,
            CorrelationId = source.CorrelationId,
            Timestamp = source.Timestamp,
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers,
        };
    }

    private static Dictionary<string, string> ReadHeaders(IDictionary<string, object?>? raw)
    {
        var headers = new Dictionary<string, string>(raw?.Count ?? 0, StringComparer.Ordinal);
        if (raw is null)
        {
            return headers;
        }

        foreach (var (name, value) in raw)
        {
            if (value is not null && !name.StartsWith(ReservedPrefix, StringComparison.Ordinal) && !BrokerHeaders.Contains(name))
            {
                headers[name] = ToText(value);
            }
        }

        return headers;
    }

    // The publisher chooses the timestamp, and a value outside the range of a date must not throw inside the consumer's callback, which would leave the message unsettled.
    private static bool InDateRange(long unixSeconds) =>
        unixSeconds is >= -62135596800L and <= 253402300799L;

    private static bool TryLong(object? value, out long result)
    {
        switch (value)
        {
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    // Header strings arrive as bytes (long strings). Other AMQP scalars are given the invariant text a reader of the plain-properties profile expects.
    private static string ToText(object? value) => value switch
    {
        null => string.Empty,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        string text => text,
        bool flag => flag ? "true" : "false",
        AmqpTimestamp stamp when InDateRange(stamp.UnixTime) => DateTimeOffset.FromUnixTimeSeconds(stamp.UnixTime).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        AmqpTimestamp stamp => stamp.UnixTime.ToString(CultureInfo.InvariantCulture),
        DateTime time => (time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };
}
