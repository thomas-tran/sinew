using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>
/// Sends one message per request, in order. Storage Queues has no batch put, so a batch is a sequence: a failure at index
/// <c>i</c> leaves the earlier messages sent and is reported as <see cref="SendBatchException"/> with every index from <c>i</c>,
/// which is the prefix rule the relay relies on. Sequential sends cost one round trip each; throughput is not measured.
/// </summary>
internal sealed class StorageQueueSender(QueueClient queue, TimeProvider time) : ITransportSender
{
    // The service drops a message after 7 days by default. Sinew's own expiry, in the envelope, is enforced by the consumer.
    private static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);

    public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
    {
        for (var i = 0; i < batch.Length; i++)
        {
            try
            {
                await SendOneAsync(batch.Span[i], ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Any failure of one message becomes a SendBatchException that names it and the messages after it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                throw new SendBatchException(Enumerable.Range(i, batch.Length - i).ToArray(), ex);
            }
        }
    }

    private async Task SendOneAsync(OutgoingEnvelope envelope, CancellationToken ct)
    {
        var frame = MessageFrame.Encode(envelope.Headers, envelope.Payload.Span);
        if (frame.Length > MessageFrame.MaxFrameBytes)
        {
            throw new ArgumentException(
                $"Message {envelope.MessageId} needs {frame.Length} bytes ({envelope.Payload.Length}-byte payload plus headers). A Storage Queues message holds at most " +
                $"{MessageFrame.MaxFrameBytes} bytes before Base64 encoding (64 KiB after). Send a smaller payload, or use claim check for large payloads (planned, not yet available).");
        }

        var visibility = VisibilityFor(envelope);
        await queue.SendMessageAsync(BinaryData.FromBytes(frame), visibility, NeverExpires, ct).ConfigureAwait(false);
    }

    /// <summary>The initial invisibility that holds a message until its delivery time, rounded up: the service counts whole seconds and a message must never arrive early.</summary>
    private TimeSpan? VisibilityFor(OutgoingEnvelope envelope)
    {
        if (envelope.DeliverAt is not { } deliverAt)
        {
            return null;
        }

        var delay = deliverAt - time.GetUtcNow();
        if (delay <= TimeSpan.Zero)
        {
            return null;
        }

        if (delay > AzureStorageQueuesTransport.MaxDelay)
        {
            throw new ArgumentException(
                $"Message {envelope.MessageId} is due in {delay}, beyond the 7 days Storage Queues can hold a message invisible. " +
                "Keep the schedule in the Sinew store and send the message when it is within 7 days of its time.");
        }

        return TimeSpan.FromSeconds(Math.Ceiling(delay.TotalSeconds));
    }
}
