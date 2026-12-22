using System;
using System.Collections.Generic;
using RabbitMQ.Client;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>The entities the topology names are the ones the senders and receivers of the adapter use. No broker is needed.</summary>
public sealed class RabbitMqTopologyTests
{
    private static ITransportTopology Create(Action<RabbitMqOptions>? configure = null)
    {
        var options = new RabbitMqOptions();
        options.RetryDelays.Clear();
        options.RetryDelays.Add(TimeSpan.FromSeconds(1));
        options.RetryDelays.Add(TimeSpan.FromSeconds(5));
        configure?.Invoke(options);
        return Assert.IsAssignableFrom<ITransportTopology>(
            new RabbitMqTransport("rabbitmq", new ConnectionFactory { Uri = new Uri("amqp://guest:guest@127.0.0.1:1") }, options));
    }

    private static IReadOnlyList<EntityAccess> Sender(ITransportTopology topology) =>
        topology.DescribeSender(new SenderDescriptor { Route = "orders", Destination = "orders" });

    private static IReadOnlyList<EntityAccess> Receiver(ITransportTopology topology, bool ordered = false) =>
        topology.DescribeReceiver(new SubscriptionDescriptor { Subscription = "billing", Source = "orders", Ordered = ordered });

    [Fact]
    public void A_sender_sends_to_the_mapped_queue_or_exchange()
    {
        Assert.Equal([new(EntityRight.Send, "queue", "shop.orders")], Sender(Create(o => o.Queue("orders", "shop.orders"))));
        Assert.Equal([new(EntityRight.Send, "exchange", "shop.events")], Sender(Create(o => o.Exchange("orders", "shop.events"))));
    }

    [Fact]
    public void A_receiver_also_sends_to_its_dead_letter_and_retry_queues()
    {
        Assert.Equal(
            [
                new(EntityRight.Receive, "queue", "orders"),
                new(EntityRight.Send, "queue", "orders.dead"),
                new(EntityRight.Send, "queue", "orders.retry.1000"),
                new(EntityRight.Send, "queue", "orders.retry.5000"),
            ],
            Receiver(Create()));
    }

    [Fact]
    public void An_ordered_receiver_holds_its_retries_so_it_sends_to_no_retry_queue()
    {
        Assert.Equal(
            [new(EntityRight.Receive, "queue", "orders"), new(EntityRight.Send, "queue", "orders.dead")],
            Receiver(Create(), ordered: true));
    }

    [Fact]
    public void Without_a_dead_letter_queue_nothing_is_sent_to_it()
    {
        Assert.Equal([new(EntityRight.Receive, "queue", "orders")], Receiver(Create(o => o.DeadLetterQueue = false), ordered: true));
    }

    [Fact]
    public void A_receiver_of_an_exchange_reads_its_own_queue()
    {
        Assert.Equal(new EntityAccess(EntityRight.Receive, "queue", "shop.events.billing"), Receiver(Create(o => o.Exchange("orders", "shop.events")))[0]);
        Assert.Equal(
            new EntityAccess(EntityRight.Receive, "queue", "billing-inbox"),
            Receiver(Create(o => o.Exchange("orders", "shop.events").Subscription("orders", "billing", "billing-inbox")))[0]);
    }
}
