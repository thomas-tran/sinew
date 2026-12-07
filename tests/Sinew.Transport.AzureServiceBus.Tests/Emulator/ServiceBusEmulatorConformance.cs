using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// The transport conformance kit (CK-T01 to CK-T06) against the Azure Service Bus emulator: the real SDK clients over AMQP, the real
/// management API, in <see cref="ServiceBusTopologyMode.CreateMissing"/> mode so every case also exercises entity creation. It is the
/// counterpart of <see cref="AzureServiceBusConformance"/>, which runs the same cases over the fake. Runs only with
/// <c>SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y</c>; otherwise every case is skipped. The emulator is not the service: a pass says the
/// adapter keeps the contract over the real client libraries and the emulator's broker, not that a namespace behaves the same.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ServiceBusEmulatorConformance(ServiceBusEmulatorFixture emulator) : TransportConformanceTests
{
    protected override TimeSpan RetryDelay => TimeSpan.FromSeconds(1);

    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct)
    {
        emulator.SkipUnlessAvailable();
        // The transport owns and disposes the client; the administration client holds no connection.
        return new(new AzureServiceBusTransport(
            "emulator", new ServiceBusClient(emulator.ConnectionString), new ServiceBusAdministrationClient(emulator.AdministrationConnectionString), EmulatorHarness.DefaultOptions()));
    }
}
