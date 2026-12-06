using System;

namespace Sinew.Messaging;

/// <summary>Settings for the hosted services that run the relay, the receivers and the maintenance loop. Passed to <see cref="SinewMessagingBuilder.UseHost"/>.</summary>
public sealed class MessagingHostOptions
{
    /// <summary>Runs the outbox relay in this host. Turn it off for an instance that only receives. Default <see langword="true"/>.</summary>
    public bool RunRelay { get; set; } = true;

    /// <summary>Runs a receiver for every subscription in this host. Turn it off for an instance that only relays. Default <see langword="true"/>.</summary>
    public bool RunReceivers { get; set; } = true;

    /// <summary>Runs the maintenance loop (saga tombstone purge) in this host. Default <see langword="true"/>.</summary>
    public bool RunMaintenance { get; set; } = true;

    /// <summary>
    /// How long a stop waits for work in flight before it cancels it: the handlers of a receiver, the batch the relay is sending.
    /// Keep it below <c>HostOptions.ShutdownTimeout</c> (30 seconds by default), or the host gives up first and nothing is drained.
    /// Zero cancels at once. Default 25 seconds.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>The time between maintenance runs. Default one minute.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most saga tombstones one maintenance run deletes. A run repeats at once while it finds a full batch. Default 500.</summary>
    public int SagaPurgeBatchSize { get; set; } = 500;
}
