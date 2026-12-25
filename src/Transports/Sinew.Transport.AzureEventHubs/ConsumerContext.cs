using System;
using System.Threading;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>What all partitions of one receiver share.</summary>
internal sealed class ConsumerContext(
    string hub, string consumerGroup, IMessageSink sink, bool ordered, int maxInFlight, AzureEventHubsOptions options, TimeProvider time, ILogger logger, EventHubsTelemetry telemetry)
{
    public string Hub => hub;

    public string ConsumerGroup => consumerGroup;

    public string Entity { get; } = hub + "/" + consumerGroup;

    public IMessageSink Sink => sink;

    public bool Ordered => ordered;

    /// <summary>One slot per event a handler holds, across the partitions of the receiver.</summary>
    public SemaphoreSlim Slots { get; } = new(maxInFlight, maxInFlight);

    public AzureEventHubsOptions Options => options;

    public TimeProvider Time => time;

    public ILogger Logger => logger;

    public EventHubsTelemetry Telemetry => telemetry;
}
