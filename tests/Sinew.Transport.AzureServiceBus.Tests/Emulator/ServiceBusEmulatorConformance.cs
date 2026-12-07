using System;
using System.Collections.Concurrent;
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
        var admin = new ServiceBusAdministrationClient(emulator.AdministrationConnectionString);
        // The transport owns and disposes the client; the administration client holds no connection.
        var transport = new AzureServiceBusTransport("emulator", new ServiceBusClient(emulator.ConnectionString), admin, EmulatorHarness.DefaultOptions());
        return new(new CleaningTransport(transport, admin));
    }

    /// <summary>
    /// Forwards to the transport and deletes the queues the kit's cases made it create when the case ends. The kit names its queues
    /// at random, so this is the only place that knows them; the emulator allows only 50 queues.
    /// </summary>
    private sealed class CleaningTransport(AzureServiceBusTransport inner, ServiceBusAdministrationClient admin) : ITransport
    {
        private readonly ConcurrentBag<string> _destinations = [];

        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
        {
            _destinations.Add(route.Destination);
            return inner.CreateSenderAsync(route, ct);
        }

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
        {
            _destinations.Add(subscription.Source);
            return inner.CreateReceiverAsync(subscription, sink, ct);
        }

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await EmulatorCleanup.DeleteAsync(admin, _destinations.ToArray());
        }
    }
}
