using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Finds out whether the entities exist, with the data-plane rights of a sender or receiver and no management right.</summary>
internal sealed class EventHubsEntities(IEventHubsConnector connector, Func<string, EventHubProducerClient> producer, bool createContainer)
{
    public async Task RequireHubAsync(string hub, CancellationToken ct)
    {
        try
        {
            await producer(hub).GetEventHubPropertiesAsync(ct).ConfigureAwait(false);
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

    /// <summary>
    /// Says what is wrong with the consumer group when the client's own check at start failed because of it. Nothing else may open the group
    /// to find out: a second reader on a partition that is moving to this instance delays the move.
    /// </summary>
    /// <returns>The error to throw, or <see langword="null"/> when the failure was about something else.</returns>
    public static EventHubsTopologyException? ConsumerGroupError(string hub, string group, AggregateException failure)
    {
        var entity = hub + "/" + group;
        return failure.Flatten().InnerExceptions.FirstOrDefault(e => e is EventHubsException or UnauthorizedAccessException) switch
        {
            EventHubsException { Reason: EventHubsException.FailureReason.ResourceNotFound } ex => new EventHubsTopologyException(
                entity,
                $"Consumer group '{group}' of event hub '{hub}' does not exist. Create it, or map the consumer to the right one with ConsumerGroup(destination, consumer, consumerGroup). This transport creates no consumer groups.",
                ex),
            EventHubsException ex => new EventHubsTopologyException(
                entity, $"Consumer group '{group}' of event hub '{hub}' could not be opened. Check that it exists. The service said: {ex.Reason}.", ex),
            UnauthorizedAccessException ex => new EventHubsTopologyException(
                entity, $"Reading event hub '{hub}' through consumer group '{group}' was refused. Grant the identity 'Azure Event Hubs Data Receiver'.", ex),
            _ => null,
        };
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
