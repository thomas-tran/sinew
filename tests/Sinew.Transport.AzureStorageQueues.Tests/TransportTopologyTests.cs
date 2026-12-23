using System;
using Azure.Storage.Queues;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>The entities the topology names are the queues the senders and receivers of the adapter use.</summary>
public sealed class TransportTopologyTests
{
    private static ITransportTopology Create(Action<AzureStorageQueuesOptions>? configure = null)
    {
        var options = new AzureStorageQueuesOptions();
        configure?.Invoke(options);
        return Assert.IsAssignableFrom<ITransportTopology>(
            new AzureStorageQueuesTransport("queues", o => new QueueServiceClient("UseDevelopmentStorage=true", o), options));
    }

    [Fact]
    public void A_sender_and_a_receiver_use_the_queue_the_destination_maps_to()
    {
        var topology = Create(o => o.QueueNamePrefix = "shop-");

        Assert.Equal([new(EntityRight.Send, "queue", "shop-orders")], topology.DescribeSender(new SenderDescriptor { Route = "orders", Destination = "orders" }));
        Assert.Equal([new(EntityRight.Receive, "queue", "shop-orders")], topology.DescribeReceiver(new SubscriptionDescriptor { Subscription = "billing", Source = "orders" }));
    }
}
