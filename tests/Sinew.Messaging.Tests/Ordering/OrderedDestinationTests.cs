using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Ordering;

/// <summary>Which senders are created as ordered. A broker that creates the queue on the first send needs to know, or an ordered subscription cannot use it.</summary>
public class OrderedDestinationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyDictionary<string, bool>> RelayedAsync(Action<SinewMessagingBuilder> configure)
    {
        await using var shared = new SharedInfrastructure();
        var transport = new SenderLog(shared.Broker);
        await using var app = HostedApp.Create(shared, configure, transport: transport, subscribe: false);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "a"), Ct);
        await app.PublishAsync(new CustomerNotified(Guid.NewGuid()), Ct);

        await app.Relay.RunOnceAsync(Ct);

        return transport.Ordered;
    }

    [Fact]
    public async Task Without_a_setting_no_sender_is_ordered_although_a_contract_has_an_ordering_key()
    {
        var senders = await RelayedAsync(_ => { });

        Assert.Equal([new("notifications", false), new("shipping", false)], senders.OrderBy(s => s.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_relay_creates_an_ordered_sender_for_a_destination_that_keeps_order()
    {
        var senders = await RelayedAsync(messaging => messaging.KeepOrder("shipping"));

        Assert.True(senders["shipping"]);
        Assert.False(senders["notifications"]);
    }

    [Fact]
    public async Task A_direct_publish_creates_an_ordered_sender_as_well()
    {
        var senders = await RelayedAsync(messaging => messaging.PublishDirect("shipping").KeepOrder("shipping"));

        Assert.True(senders["shipping"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ordered_subscription_makes_its_destination_ordered_in_a_process_that_receives(bool receives)
    {
        var senders = await RelayedAsync(messaging => messaging
            .Subscribe("shipping", "shipping-ordered", options => options.OrderedByKey = true)
            .UseHost(host => host.RunReceivers = receives));

        Assert.Equal(receives, senders["shipping"]);
    }

    [Fact]
    public async Task Keeping_order_for_a_destination_no_contract_uses_is_refused()
    {
        await using var shared = new SharedInfrastructure();

        var failure = Assert.Throws<InvalidOperationException>(() => HostedApp.Create(shared, messaging => messaging.KeepOrder("shiping")));

        Assert.Contains("KeepOrder", failure.Message, StringComparison.Ordinal);
        Assert.Contains("shiping", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_host_does_not_start_when_the_transport_cannot_keep_order()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new SenderLog(shared.Broker) { Capabilities = shared.Broker.Capabilities with { Ordering = OrderingModel.None } };
        await using var app = HostedApp.Create(shared, messaging => messaging.KeepOrder("shipping"), transport: transport);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync(Ct));

        Assert.Contains("shipping", failure.Message, StringComparison.Ordinal);
        Assert.Contains("OrderingModel.None", failure.Message, StringComparison.Ordinal);
    }

    private sealed class SenderLog(ITransport inner) : ITransport
    {
        private readonly ConcurrentDictionary<string, bool> _ordered = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, bool> Ordered => _ordered;

        public string Name => inner.Name;

        public TransportCapabilities Capabilities { get; init; } = inner.Capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
        {
            _ordered[route.Destination] = route.Ordered;
            return inner.CreateSenderAsync(route, ct);
        }

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
            inner.CreateReceiverAsync(subscription, sink, ct);

        public ValueTask DisposeAsync() => default;
    }
}
