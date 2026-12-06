using System;
using System.Collections.Generic;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>Settings for <see cref="AzureStorageQueuesTransport"/>.</summary>
public sealed class AzureStorageQueuesOptions
{
    /// <summary>
    /// How long a received message stays invisible to other receivers, and the lease the adapter renews while a handler runs.
    /// Storage Queues allows 1 second to 7 days. The adapter renews at half this interval, so a short value costs more
    /// requests and a long value delays redelivery after a crashed receiver. Default 30 seconds, the service default.
    /// </summary>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest a message lease is renewed. After it the handler's token is cancelled and the message becomes visible again,
    /// so a stuck handler cannot hold a message for ever. Default 30 minutes.
    /// </summary>
    public TimeSpan MaxLeaseRenewal { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The first wait after a poll that returned no message. It doubles on each empty poll up to <see cref="MaxPollInterval"/>. Default 100 milliseconds.</summary>
    public TimeSpan MinPollInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The longest wait between polls of an empty queue, and the longest wait after a failed poll. Every poll is a billed storage
    /// transaction, so this trades delivery latency of the first message after a quiet period against cost. Default 2 seconds.
    /// </summary>
    public TimeSpan MaxPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Creates a queue when a sender or receiver for it is created (idempotent). Turn it off when the identity has no permission to
    /// create queues; a missing queue then fails at startup with its name. Default <see langword="true"/>.
    /// </summary>
    public bool CreateQueuesIfMissing { get; set; } = true;

    /// <summary>A string put in front of every destination name to form the queue name, for example <c>shop-</c>. Default empty.</summary>
    public string QueueNamePrefix { get; set; } = "";

    /// <summary>
    /// Queue names for destinations that cannot be a queue name as written, keyed by destination. A destination with an entry uses
    /// the entry as its queue name and ignores <see cref="QueueNamePrefix"/>. The name is validated, never rewritten.
    /// </summary>
    public IDictionary<string, string> QueueNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// How long a message that is not a Sinew message (not this adapter's frame) stays hidden after it is received. Storage Queues
    /// has no dead-letter queue, and deleting a foreign message would destroy it, so the adapter hides it and logs an error each time.
    /// Default 1 hour.
    /// </summary>
    public TimeSpan UndecodableMessageDelay { get; set; } = TimeSpan.FromHours(1);
}
