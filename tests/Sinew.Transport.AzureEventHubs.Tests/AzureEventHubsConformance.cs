using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Sinew.Testing.Conformance;
using Sinew.Transport.AzureEventHubs.Tests.Fakes;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>
/// The transport conformance kit against event hubs in memory, not against the service. See <see cref="Emulator.EventHubsEmulatorConformance"/>
/// for the run over the real client library.
/// </summary>
public sealed class AzureEventHubsConformance : TransportConformanceTests
{
    protected override TimeSpan RetryDelay => TimeSpan.FromSeconds(1);

    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct)
    {
        var options = new AzureEventHubsOptions { HandlerFailureDelay = TimeSpan.FromMilliseconds(50) };
        var connector = new FakeConnector(new FakeNamespace(TimeProvider.System) { CreateOnUse = true, DefaultPartitions = 4 }, options, new FakeContainer());
        return new(new AzureEventHubsTransport("hubs", connector, options));
    }
}
