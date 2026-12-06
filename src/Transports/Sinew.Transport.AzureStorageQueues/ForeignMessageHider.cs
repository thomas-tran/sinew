using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>
/// Handles a message that is not a Sinew frame. Storage Queues has no dead-letter queue and deleting would destroy the message,
/// so it is made invisible for a long time and an error is logged on every sighting. Shared by the receiver (a Base64 message with
/// the wrong frame) and the client's decoding-failed event (text that is not Base64).
/// </summary>
internal sealed class ForeignMessageHider(ILogger logger, TimeSpan delay)
{
    public async Task HideAsync(QueueClient queue, QueueMessage message, string detail, CancellationToken ct)
    {
        try
        {
            StorageQueuesLog.Undecodable(logger, queue.Name, message.MessageId, message.DequeueCount, detail, (int)delay.TotalSeconds);
            await queue.UpdateMessageAsync(message.MessageId, message.PopReceipt, visibilityTimeout: delay, cancellationToken: ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The message stays where it is and is seen again at the next poll; the failure must not stop polling.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            StorageQueuesLog.SettleFailed(logger, ex, queue.Name, message.MessageId);
        }
    }
}
