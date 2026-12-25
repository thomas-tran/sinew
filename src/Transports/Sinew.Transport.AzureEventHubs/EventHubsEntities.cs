using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Finds out whether the entities exist, with the data-plane rights of a sender or receiver and no management right.</summary>
internal sealed class EventHubsEntities(IEventHubsConnector connector, Func<string, EventHubProducerClient> producer, bool createContainer)
{
    // Opening the link is what tells whether the group exists; the wait for an event only has to be short.
    private static readonly TimeSpan ProbeWait = TimeSpan.FromMilliseconds(100);

    /// <summary>Returns the partition IDs of the event hub.</summary>
    public async Task<string[]> RequireHubAsync(string hub, CancellationToken ct)
    {
        try
        {
            return (await producer(hub).GetEventHubPropertiesAsync(ct).ConfigureAwait(false)).PartitionIds;
        }
        catch (EventHubsException ex) when (ex.Reason == EventHubsException.FailureReason.ResourceNotFound)
        {
            throw new EventHubsTopologyException(
                hub, $"Event hub '{hub}' does not exist. Create it, or map the destination to the right one with Hub(destination, hubName). This transport creates no event hubs.", ex);
        }
        catch (EventHubsException ex)
        {
            // The emulator answers with a general error when the event hub does not exist.
            throw new EventHubsTopologyException(
                hub, $"Event hub '{hub}' could not be read. Check that it exists and that the namespace can be reached from here. The service said: {ex.Reason}.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new EventHubsTopologyException(
                hub, $"Access to event hub '{hub}' was refused. Grant the identity 'Azure Event Hubs Data Sender' to send or 'Azure Event Hubs Data Receiver' to receive.", ex);
        }
    }

    public async Task RequireConsumerGroupAsync(string hub, string group, CancellationToken ct)
    {
        var partitions = await RequireHubAsync(hub, ct).ConfigureAwait(false);
        var entity = hub + "/" + group;
        var reader = connector.CreateReader(hub, group, partitions[0]);
        await using (reader.ConfigureAwait(false))
        {
            try
            {
                await reader.ReceiveBatchAsync(1, ProbeWait, ct).ConfigureAwait(false);
            }
            catch (EventHubsException ex) when (ex.Reason is EventHubsException.FailureReason.ConsumerDisconnected or EventHubsException.FailureReason.QuotaExceeded)
            {
                // Another instance owns the partition or its readers are used up, which only happens in a group that exists.
            }
            catch (EventHubsException ex) when (ex.Reason == EventHubsException.FailureReason.ResourceNotFound)
            {
                throw new EventHubsTopologyException(
                    entity,
                    $"Consumer group '{group}' of event hub '{hub}' does not exist. Create it, or map the consumer to the right one with ConsumerGroup(destination, consumer, consumerGroup). This transport creates no consumer groups.",
                    ex);
            }
            catch (EventHubsException ex)
            {
                throw new EventHubsTopologyException(
                    entity, $"Consumer group '{group}' of event hub '{hub}' could not be opened. Check that it exists. The service said: {ex.Reason}.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EventHubsTopologyException(entity, $"Reading event hub '{hub}' through consumer group '{group}' was refused. Grant the identity 'Azure Event Hubs Data Receiver'.", ex);
            }
        }
    }

    public async Task RequireCheckpointContainerAsync(CancellationToken ct)
    {
        if (connector.Checkpoints is not { } container)
        {
            throw new InvalidOperationException("This Event Hubs transport was registered without a checkpoint container, so it can only send. Pass the container URI to UseAzureEventHubs to receive.");
        }

        if (createContainer)
        {
            await container.CreateIfNotExistsAsync(cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        if (!await container.ExistsAsync(ct).ConfigureAwait(false))
        {
            throw new EventHubsTopologyException(
                container.Name,
                $"The checkpoint container '{container.Name}' does not exist. Create it and grant the identity 'Storage Blob Data Contributor' on it, or set {nameof(AzureEventHubsOptions.CreateCheckpointContainer)} for development.");
        }
    }
}
