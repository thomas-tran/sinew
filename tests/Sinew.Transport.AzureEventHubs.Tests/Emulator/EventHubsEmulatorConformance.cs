using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Transport.AzureEventHubs.Tests.Emulator;

/// <summary>
/// The transport conformance kit against the Event Hubs emulator: the real client library over AMQP, with checkpoints in Azurite. The
/// counterpart of <see cref="AzureEventHubsConformance"/>, which runs the same cases in memory. The emulator is not the service: a pass says
/// the adapter keeps the contract over the real client and the emulator's broker, not that a namespace behaves the same.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EventHubsEmulatorConformance(EventHubsEmulatorFixture emulator) : TransportConformanceTests
{
    protected override TimeSpan RetryDelay => TimeSpan.FromSeconds(1);

    protected override async ValueTask<ITransport> CreateTransportAsync(CancellationToken ct)
    {
        emulator.SkipUnlessAvailable();
        var options = new AzureEventHubsOptions { HandlerFailureDelay = TimeSpan.FromMilliseconds(100) };
        var checkpoints = await emulator.CheckpointsAtTheEndAsync(EventHubsEmulatorFixture.ConformanceHub, EventHubsEmulatorFixture.ConformanceGroup);
        var connector = new EventHubsConnector(new EventHubsAddress(null, null, emulator.ConnectionString), checkpoints, options);
        return new SharedHubTransport(new AzureEventHubsTransport("emulator", connector, options));
    }

    /// <summary>The kit names a new destination per case, and the emulator cannot create one. Every case uses the one event hub, from its end.</summary>
    private sealed class SharedHubTransport(AzureEventHubsTransport inner) : ITransport
    {
        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) =>
            inner.CreateSenderAsync(route with { Destination = EventHubsEmulatorFixture.ConformanceHub }, ct);

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
            inner.CreateReceiverAsync(subscription with { Source = EventHubsEmulatorFixture.ConformanceHub }, sink, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
