using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// Sends batches with the SDK's message batch, which knows the service's size limit. A batch larger than one Service Bus batch is split
/// and sent in order, so a failure at index <c>i</c> leaves the earlier messages sent and is reported as <see cref="SendBatchException"/>
/// with every index from the first message of the failed Service Bus batch: the prefix rule the relay relies on. A failed Service Bus batch
/// may have been accepted in part or in whole when the error is a timeout, which the consumer's inbox and the entity's duplicate
/// detection absorb.
/// </summary>
internal sealed class ServiceBusMessageSender(ServiceBusSender sender, ServiceBusDestination destination, TimeProvider time) : ITransportSender
{
    // The ordering key becomes the session ID, which the service limits to 128 characters.
    private const int MaxSessionIdLength = 128;

    public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
    {
        ServiceBusMessageBatch? current = null;
        var firstOfCurrent = 0;
        try
        {
            for (var i = 0; i < batch.Length; i++)
            {
                ServiceBusMessage message;
                try
                {
                    message = ToMessage(batch.Span[i]);
                }
                catch (ArgumentException ex)
                {
                    await FlushAsync(current, firstOfCurrent, batch.Length, ct).ConfigureAwait(false);
                    current = null;
                    throw new SendBatchException(Range(i, batch.Length), ex);
                }

                current ??= await StartBatchAsync(ct).ConfigureAwait(false);
                if (current.TryAddMessage(message))
                {
                    continue;
                }

                var wasEmpty = current.Count == 0;
                await FlushAsync(current, firstOfCurrent, batch.Length, ct).ConfigureAwait(false);
                current = null;
                if (wasEmpty)
                {
                    throw TooLarge(batch.Span[i], i, batch.Length);
                }

                firstOfCurrent = i;
                current = await StartBatchAsync(ct).ConfigureAwait(false);
                if (!current.TryAddMessage(message))
                {
                    throw TooLarge(batch.Span[i], i, batch.Length);
                }
            }

            await FlushAsync(current, firstOfCurrent, batch.Length, ct).ConfigureAwait(false);
            current = null;
        }
        finally
        {
            current?.Dispose();
        }
    }

    // A failure to open a batch is not a SendBatchException: nothing of this call is known to be unsent, so the caller resends the whole batch.
    private async Task<ServiceBusMessageBatch> StartBatchAsync(CancellationToken ct) =>
        await sender.CreateMessageBatchAsync(ct).ConfigureAwait(false);

    private async Task FlushAsync(ServiceBusMessageBatch? batch, int first, int total, CancellationToken ct)
    {
        if (batch is null || batch.Count == 0)
        {
            batch?.Dispose();
            return;
        }

        try
        {
            await sender.SendMessagesAsync(batch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any failure of one Service Bus batch becomes a SendBatchException that names its first message and every message after it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            throw new SendBatchException(Range(first, total), ex);
        }
        finally
        {
            batch.Dispose();
        }
    }

    private ServiceBusMessage ToMessage(OutgoingEnvelope envelope)
    {
        var message = new ServiceBusMessage(BinaryData.FromBytes(envelope.Payload))
        {
            MessageId = envelope.MessageId,
            ContentType = envelope.ContentType,
            Subject = envelope.Subject,
            CorrelationId = envelope.CorrelationId,
        };

        foreach (var (name, value) in envelope.Headers)
        {
            if (name.StartsWith(MessageProperties.ReservedPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Message {envelope.MessageId} has a header named '{name}'. Names that start with '{MessageProperties.ReservedPrefix}' are reserved for the Service Bus transport; rename the header.");
            }

            message.ApplicationProperties[name] = value;
        }

        if (destination.RequiresSession)
        {
            message.SessionId = SessionIdFor(envelope);
        }

        if (envelope.DeliverAt is { } deliverAt && deliverAt > time.GetUtcNow())
        {
            message.ScheduledEnqueueTime = deliverAt;
        }

        return message;
    }

    private string SessionIdFor(OutgoingEnvelope envelope)
    {
        if (string.IsNullOrEmpty(envelope.OrderingKey))
        {
            throw new ArgumentException(
                $"Message {envelope.MessageId} has no ordering key, but '{destination.EntityName}' requires sessions and the ordering key is the session ID. " +
                "Give the contract an ordering key, or send it to an entity without sessions.");
        }

        if (envelope.OrderingKey.Length > MaxSessionIdLength)
        {
            throw new ArgumentException(
                $"The ordering key of message {envelope.MessageId} is {envelope.OrderingKey.Length.ToString(CultureInfo.InvariantCulture)} characters. A Service Bus session ID holds at most {MaxSessionIdLength.ToString(CultureInfo.InvariantCulture)}. Use a shorter key.");
        }

        return envelope.OrderingKey;
    }

    private static SendBatchException TooLarge(OutgoingEnvelope envelope, int index, int total) => new(
        Range(index, total),
        new ArgumentException(
            $"Message {envelope.MessageId} does not fit in a Service Bus message ({envelope.Payload.Length.ToString(CultureInfo.InvariantCulture)}-byte payload plus headers). " +
            "The service counts headers and properties too and limits a message to 256 KB on the Standard tier. Send a smaller payload, or use claim check for large payloads (planned, not yet available)."));

    private static int[] Range(int first, int total) => Enumerable.Range(first, total - first).ToArray();
}

/// <summary>The application property names the transport writes itself.</summary>
internal static class MessageProperties
{
    /// <summary>Headers with this prefix are refused on send, so a header cannot spoof the transport's own properties.</summary>
    public const string ReservedPrefix = "sinew.";

    /// <summary>On a copy made for a delayed retry: the message ID of the first delivery, which the envelope reports as the native ID.</summary>
    public const string OriginMessageId = "sinew.origin-message-id";

    /// <summary>On a copy made for a delayed retry: how many deliveries came before it, so the delivery count keeps growing.</summary>
    public const string Redeliveries = "sinew.redeliveries";
}
