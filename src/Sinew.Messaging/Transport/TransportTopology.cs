using System.Collections.Generic;

namespace Sinew.Messaging;

/// <summary>
/// An <see cref="ITransport"/> that can name the broker entities behind a destination. Optional: without it
/// <see cref="MessagingTopology"/> reports the logical destination, because only the adapter knows how a destination maps to a queue,
/// a topic or an exchange. The answers come from configuration: an implementation does not connect to the broker.
/// </summary>
public interface ITransportTopology
{
    /// <summary>The entities a sender for this route sends to.</summary>
    /// <param name="route">The route, as given to <see cref="ITransport.CreateSenderAsync"/>.</param>
    /// <returns>One entry per entity and right.</returns>
    IReadOnlyList<EntityAccess> DescribeSender(SenderDescriptor route);

    /// <summary>The entities a receiver for this subscription receives from, and those it sends to itself, for example to delay a retry.</summary>
    /// <param name="subscription">The subscription, as given to <see cref="ITransport.CreateReceiverAsync"/>.</param>
    /// <returns>One entry per entity and right.</returns>
    IReadOnlyList<EntityAccess> DescribeReceiver(SubscriptionDescriptor subscription);
}

/// <summary>What an identity does with a broker entity. The right to create or inspect entities is not part of it.</summary>
public enum EntityRight
{
    /// <summary>Puts messages on the entity.</summary>
    Send,

    /// <summary>Takes messages from the entity and settles them.</summary>
    Receive,
}

/// <summary>One right on one broker entity.</summary>
/// <param name="Right">What is done with the entity.</param>
/// <param name="Kind">The kind of entity in the broker's own words, in lower case, for example <c>queue</c>, <c>topic</c> or <c>subscription</c>.</param>
/// <param name="Entity">The name of the entity on the broker. Never a host name, a connection string or a credential.</param>
public sealed record EntityAccess(EntityRight Right, string Kind, string Entity);
