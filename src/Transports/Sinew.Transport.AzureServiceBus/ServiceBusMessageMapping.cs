using System;
using System.Collections.Generic;
using System.Globalization;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// How a received Service Bus message becomes a Sinew envelope and how a settlement decision becomes dead-letter details. Shared by the
/// receiver of this package and by the Azure Functions adapter, so a message means the same thing whichever of them delivered it.
/// </summary>
internal static class ServiceBusMessageMapping
{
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
    public static int TotalDeliveries(ServiceBusReceivedMessage message)
    {
        var before = message.ApplicationProperties.TryGetValue(MessageProperties.Redeliveries, out var value) && value is int count ? count : 0;
        return before + message.DeliveryCount;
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

    private static Dictionary<string, string> ReadHeaders(ServiceBusReceivedMessage message)
    {
        var headers = new Dictionary<string, string>(message.ApplicationProperties.Count, StringComparer.Ordinal);
        foreach (var (name, value) in message.ApplicationProperties)
        {
            if (value is not null && !name.StartsWith(MessageProperties.ReservedPrefix, StringComparison.Ordinal))
            {
                headers[name] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return headers;
    }
}
