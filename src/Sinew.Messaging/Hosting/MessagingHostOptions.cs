using System;

namespace Sinew.Messaging;

/// <summary>Settings for the hosted services that run the relay, the receivers and the maintenance loop. Passed to <see cref="SinewMessagingBuilder.UseHost"/>.</summary>
public sealed class MessagingHostOptions
{
    /// <summary>Runs the outbox relay in this host. Turn it off for an instance that only receives. Default <see langword="true"/>.</summary>
    public bool RunRelay { get; set; } = true;

    /// <summary>Runs a receiver for every subscription in this host. Turn it off for an instance that only relays. Default <see langword="true"/>.</summary>
    public bool RunReceivers { get; set; } = true;

    /// <summary>Runs the maintenance loops in this host: the saga tombstone purge and, when <see cref="SinewMessagingBuilder.UseRetention"/> is called, the retention loop. Default <see langword="true"/>.</summary>
    public bool RunMaintenance { get; set; } = true;

    /// <summary>
    /// Runs the schedules registered with <see cref="SinewMessagingBuilder.Recurring{T}"/> in this host. Safe in every instance: an
    /// occurrence is staged once however many run. Needs a store with recurring support. Default <see langword="false"/>, so an application that
    /// calls <see cref="RecurringScheduler.RunAsync"/> itself keeps the only loop.
    /// </summary>
    public bool RunRecurring { get; set; }

    /// <summary>
    /// How long a stop waits for work in flight before it cancels it: the handlers of a receiver, the batch the relay is sending.
    /// Keep it below <c>HostOptions.ShutdownTimeout</c> (30 seconds by default), or the host gives up first and nothing is drained.
    /// Zero cancels at once. Default 25 seconds.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// How often the host measures the outbox backlog and the consumer backlogs for the <c>sinew.outbox.backlog</c>,
    /// <c>sinew.outbox.oldest_age</c> and <c>sinew.consumer.backlog</c> gauges. Each measurement is a store or broker query, so this is
    /// a cost per instance: the gauges read the last result and cost nothing between samples. <see cref="TimeSpan.Zero"/> turns sampling
    /// off. The outbox is sampled by an instance that runs the relay. Default 15 seconds.
    /// </summary>
    public TimeSpan BacklogSampleInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The time between maintenance runs. Default one minute.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most saga tombstones one maintenance run deletes. A run repeats at once while it finds a full batch. Default 500.</summary>
    public int SagaPurgeBatchSize { get; set; } = 500;

    /// <summary>
    /// The first wait before the host replaces a receiver whose delivery loop died. The wait doubles for each further fault up to
    /// <see cref="ReceiverRestartMaxDelay"/>. Applies to receivers that implement <see cref="IFaultReportingReceiver"/>. Default one second.
    /// </summary>
    public TimeSpan ReceiverRestartMinDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between receiver restarts. Default one minute.</summary>
    public TimeSpan ReceiverRestartMaxDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a restarted receiver must run before the restart wait goes back to <see cref="ReceiverRestartMinDelay"/>. A receiver
    /// that dies sooner is treated as the same outage and waits longer. Default one minute.
    /// </summary>
    public TimeSpan ReceiverHealthyAfter { get; set; } = TimeSpan.FromMinutes(1);
}
