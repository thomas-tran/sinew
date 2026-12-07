using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Sinew.Testing.Conformance;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>
/// The transport conformance kit against the in-memory fake namespace, not against Service Bus: no Service Bus emulator image was
/// available when this was written (see <see cref="ServiceBusEmulatorConformance"/> for the run against the emulator). It shows the
/// adapter keeps the transport contract over the SDK's client types; it says nothing about the real service's behaviour.
/// The fake's entities are created through the adapter in <see cref="ServiceBusTopologyMode.CreateMissing"/> mode, which also
/// exercises creation.
/// </summary>
public sealed class AzureServiceBusConformance : TransportConformanceTests
{
    protected override TimeSpan RetryDelay => TimeSpan.FromSeconds(1);

    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct)
    {
        var broker = new FakeBroker(TimeProvider.System);
        var options = new AzureServiceBusOptions
        {
            Topology = ServiceBusTopologyMode.CreateMissing,
            DuplicateDetectionWindow = TimeSpan.FromMinutes(10),
            ReceiveWait = TimeSpan.FromMilliseconds(50),
            MinFailureBackoff = TimeSpan.FromMilliseconds(10),
            MaxFailureBackoff = TimeSpan.FromMilliseconds(100),
        };
        return new(new AzureServiceBusTransport("bus", new FakeServiceBusClient(broker), new FakeAdministrationClient(broker), options));
    }
}
