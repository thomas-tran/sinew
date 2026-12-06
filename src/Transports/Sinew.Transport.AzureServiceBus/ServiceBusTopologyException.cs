using System;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// A queue, topic or subscription is missing or does not fit the configuration. Thrown at startup, when a sender or receiver is created
/// or <see cref="AzureServiceBusTransport.PrepareTopologyAsync"/> runs, so the problem shows at deployment and not on the first message.
/// </summary>
public sealed class ServiceBusTopologyException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="entityName">The entity: a queue or topic name, or <c>topic/subscription</c>.</param>
    /// <param name="message">What is wrong and what to do.</param>
    /// <param name="innerException">The broker or management error, when there is one.</param>
    public ServiceBusTopologyException(string entityName, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        EntityName = entityName;
    }

    /// <summary>The entity: a queue or topic name, or <c>topic/subscription</c> for a subscription.</summary>
    public string EntityName { get; }
}
