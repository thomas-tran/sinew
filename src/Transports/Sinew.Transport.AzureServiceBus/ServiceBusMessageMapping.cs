using System;
using System.Collections.Generic;
using System.Globalization;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// How a received Service Bus message becomes a Sinew envelope and how a settlement decision becomes dead-letter details. Shared by the
/// receiver of this package and by the Azure Functions adapter, so a message means the same thing whichever of them delivered it.
/// </summary>
internal static class ServiceBusMessageMapping
{
    /// <summary>
    /// The refusal of a message whose body is an AMQP value or sequence, or null when the body is binary. Sinew sends binary, and the SDK
    /// throws when any other body is read, so a sender of one would otherwise fail every delivery.
    /// </summary>
    public static SettlementDecision? RefusalOf(ServiceBusReceivedMessage message)
    {
        var bodyType = message.GetRawAmqpMessage().Body.BodyType;
        return bodyType == AmqpMessageBodyType.Data
            ? null
            : SettlementDecision.Reject(RejectReason.InvalidEnvelope, $"The message body is an AMQP {bodyType} section, and Sinew reads only binary data sections.");
    }

    /// <summary>The message ID for a log line. The sender chooses it, so it may hold line breaks.</summary>
    public static string LogId(ServiceBusReceivedMessage message) => WireText.Show(message.MessageId ?? string.Empty);

    public static IncomingEnvelope ToEnvelope(ServiceBusReceivedMessage message, IReceivedMessage received) => new()
    {
        Headers = ReadHeaders(message),
        Payload = message.Body.ToMemory(),
        DeliveryCount = TotalDeliveries(message),
        EnqueuedAt = message.EnqueuedTime == default ? null : message.EnqueuedTime,
        NativeMessageId = NativeId(message),
        NativeCorrelationId = message.CorrelationId,
        NativeSubject = message.Subject,
        NativeContentType = message.ContentType,
        Received = received,
    };

    /// <summary>True when the service says the lock is gone: another receiver may hold the message, or it was redelivered.</summary>
    public static bool IsLockLost(ServiceBusException ex) =>
        ex.Reason is ServiceBusFailureReason.MessageLockLost or ServiceBusFailureReason.SessionLockLost;

    /// <summary>The ID the first delivery had. A copy made for a delayed retry carries it in a property, so the consumer sees one identity.</summary>
    public static string NativeId(ServiceBusReceivedMessage message) =>
        message.ApplicationProperties.TryGetValue(MessageProperties.OriginMessageId, out var origin) && origin is string id ? id : message.MessageId;

    /// <summary>The service's delivery count plus the deliveries before the copy that is being delivered now.</summary>
    /// <remarks>
    /// Any sender can set the property, so it can only add deliveries: a negative value would buy a message more retries than the policy
    /// allows, and a huge one would overflow into a negative count.
    /// </remarks>
    public static int TotalDeliveries(ServiceBusReceivedMessage message)
    {
        var before = message.ApplicationProperties.TryGetValue(MessageProperties.Redeliveries, out var value) && value is int count && count > 0 ? count : 0;
        return (int)Math.Min((long)before + message.DeliveryCount, int.MaxValue);
    }

    public static Dictionary<string, object> DeadLetterProperties(SettlementDecision decision)
    {
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        if (decision.Properties is { } extra)
        {
            foreach (var (name, value) in extra)
            {
                properties[name] = value;
            }
        }

        return properties;
    }

    // A publisher that writes an AMQP timestamp gets a DateTime or DateTimeOffset here. Convert.ToString would give "12/05/2026 11:30:00":
    // no fraction, no zone, and a month-first layout that only the invariant culture reads. Round-trip UTC text keeps the instant.
    // AMQP timestamps are UTC, so a DateTime of unspecified kind is taken as UTC rather than shifted by the machine zone.
    private static string ToText(object value) => value switch
    {
        DateTime time => (time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static Dictionary<string, string> ReadHeaders(ServiceBusReceivedMessage message)
    {
        var headers = new Dictionary<string, string>(message.ApplicationProperties.Count, StringComparer.Ordinal);
        foreach (var (name, value) in message.ApplicationProperties)
        {
            if (value is not null && !name.StartsWith(MessageProperties.ReservedPrefix, StringComparison.Ordinal))
            {
                headers[name] = ToText(value);
            }
        }

        return headers;
    }
}
