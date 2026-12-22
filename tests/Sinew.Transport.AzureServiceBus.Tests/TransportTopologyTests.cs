using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>The entities the topology names are the ones the senders and receivers of the adapter use, with the rights they need.</summary>
public sealed class TransportTopologyTests
{
    private static async Task<IReadOnlyList<EntityAccess>> SenderAsync(string destination, Action<AzureServiceBusOptions>? configure = null)
    {
        await using var harness = new ServiceBusHarness(configure);
        return Assert.IsAssignableFrom<ITransportTopology>(harness.Transport)
            .DescribeSender(new SenderDescriptor { Route = destination, Destination = destination });
    }

    private static async Task<IReadOnlyList<EntityAccess>> ReceiverAsync(string source, Action<AzureServiceBusOptions>? configure = null)
    {
        await using var harness = new ServiceBusHarness(configure);
        return Assert.IsAssignableFrom<ITransportTopology>(harness.Transport)
            .DescribeReceiver(new SubscriptionDescriptor { Subscription = "billing", Source = source });
    }

    [Fact]
    public async Task A_sender_sends_to_the_mapped_queue_or_topic()
    {
        Assert.Equal([new(EntityRight.Send, "queue", "orders")], await SenderAsync("orders"));
        Assert.Equal([new(EntityRight.Send, "queue", "shop-orders")], await SenderAsync("orders", o => o.Queue("orders", "shop-orders")));
        Assert.Equal([new(EntityRight.Send, "topic", "shop-events")], await SenderAsync("orders", o => o.Topic("orders", "shop-events")));
    }

    [Fact]
    public async Task A_receiver_of_a_queue_without_sessions_also_sends_to_it_because_a_delayed_retry_is_a_scheduled_copy()
    {
        Assert.Equal(
            [new(EntityRight.Receive, "queue", "shop-orders"), new(EntityRight.Send, "queue", "shop-orders")],
            await ReceiverAsync("orders", o => o.Queue("orders", "shop-orders")));
    }

    [Fact]
    public async Task A_receiver_of_a_queue_with_sessions_only_receives()
    {
        Assert.Equal(
            [new(EntityRight.Receive, "queue", "orders")],
            await ReceiverAsync("orders", o => o.Queue("orders", requiresSession: true)));
    }

    [Fact]
    public async Task A_receiver_of_a_topic_receives_from_its_subscription_only()
    {
        Assert.Equal(
            [new(EntityRight.Receive, "subscription", "shop-events/billing")],
            await ReceiverAsync("orders", o => o.Topic("orders", "shop-events")));
        Assert.Equal(
            [new(EntityRight.Receive, "subscription", "shop-events/billing-v2")],
            await ReceiverAsync("orders", o => o.Topic("orders", "shop-events").Subscription("orders", "billing", "billing-v2")));
    }
}
