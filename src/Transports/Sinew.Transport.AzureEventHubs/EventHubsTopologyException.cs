using System;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// An event hub, a consumer group or the checkpoint container is missing or cannot be read. Thrown at startup, when a sender or receiver is
/// created or <see cref="AzureEventHubsTransport.CheckTopologyAsync"/> runs, so the problem shows at deployment and not on the first event.
/// </summary>
public sealed class EventHubsTopologyException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityName">The entity: an event hub, <c>hub/consumer-group</c>, or the checkpoint container.</param>
    /// <param name="message">What is wrong and what to do.</param>
    /// <param name="innerException">The service error, when there is one.</param>
    public EventHubsTopologyException(string entityName, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        EntityName = entityName;
    }

    /// <summary>The entity: an event hub, <c>hub/consumer-group</c>, or the checkpoint container.</summary>
    public string EntityName { get; }
}
