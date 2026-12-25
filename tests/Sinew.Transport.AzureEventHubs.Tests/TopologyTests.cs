using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.EventHubs;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>Missing entities show at startup, and the topology names the entities the adapter uses.</summary>
public sealed class TopologyTests
{
    private static readonly SubscriptionDescriptor Billing = new() { Subscription = "billing", Source = "orders" };

    [Fact]
    public async Task The_startup_check_passes_when_every_mapped_entity_exists()
    {
        await using var harness = new EventHubsHarness(o => o.Hub("orders").ConsumerGroup("orders", "billing"));

        await harness.Transport.CheckTopologyAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_missing_event_hub_fails_the_check_and_is_named()
    {
        await using var harness = new EventHubsHarness(o => o.Hub("invoices", "invoices-v2"));

        Assert.Equal("invoices-v2", (await CheckFailsAsync(harness)).EntityName);
        Assert.Equal("payments", (await Assert.ThrowsAsync<EventHubsTopologyException>(() => harness.SenderAsync("payments"))).EntityName);
    }

    [Fact]
    public async Task A_consumer_group_mapped_on_a_missing_event_hub_fails_the_check()
    {
        await using var harness = new EventHubsHarness(o => o.ConsumerGroup("invoices", "billing"));

        Assert.Equal("invoices", (await CheckFailsAsync(harness)).EntityName);
    }

    [Fact]
    public async Task A_missing_consumer_group_fails_the_start_of_its_receiver_and_is_named()
    {
        await using var harness = new EventHubsHarness();

        var error = await StartFailsAsync(harness, "shipping");

        Assert.Equal("orders/shipping", error.EntityName);
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Any_other_failure_to_open_a_consumer_group_names_it_too()
    {
        await using var harness = new EventHubsHarness();
        harness.Connector.FailStart = new EventHubsException(true, "orders", "try again", EventHubsException.FailureReason.GeneralError);

        var error = await StartFailsAsync(harness, "billing");

        Assert.Equal("orders/billing", error.EntityName);
        Assert.Same(harness.Connector.FailStart, error.InnerException);
    }

    [Fact]
    public async Task Access_that_is_refused_names_the_role_to_grant()
    {
        await using var harness = new EventHubsHarness();
        harness.Connector.FailStart = new UnauthorizedAccessException("Unauthorized access. 'Listen' claim(s) are required.");

        Assert.Contains("Azure Event Hubs Data Receiver", (await StartFailsAsync(harness, "billing")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_that_is_not_about_the_consumer_group_is_not_renamed()
    {
        await using var harness = new EventHubsHarness();
        harness.Connector.FailStart = new RequestFailedException(403, "the storage account refused");
        await using var receiver = await harness.Transport.CreateReceiverAsync(Billing, new Listener(null), CancellationToken.None);

        var error = await Assert.ThrowsAsync<AggregateException>(async () => await receiver.StartAsync(CancellationToken.None));

        Assert.Same(harness.Connector.FailStart, error.InnerException);
    }

    [Fact]
    public async Task A_missing_checkpoint_container_fails_a_receiver_but_not_a_service_that_only_sends()
    {
        await using var harness = new EventHubsHarness(o => o.Hub("orders"), containerExists: false);

        await harness.Transport.CheckTopologyAsync(CancellationToken.None);
        await harness.SenderAsync();
        var error = await Assert.ThrowsAsync<EventHubsTopologyException>(async () => await harness.Transport.CreateReceiverAsync(Billing, new Listener(null), CancellationToken.None));

        Assert.Equal("checkpoints", error.EntityName);
        Assert.False(harness.Container!.Present);
    }

    [Fact]
    public async Task A_missing_checkpoint_container_is_created_when_asked()
    {
        await using var harness = new EventHubsHarness(o => o.CreateCheckpointContainer = true, containerExists: false);

        await harness.Transport.CreateReceiverAsync(Billing, new Listener(null), CancellationToken.None);

        Assert.True(harness.Container!.Present);
    }

    [Fact]
    public async Task A_transport_without_a_checkpoint_container_sends_and_refuses_to_receive()
    {
        await using var harness = new EventHubsHarness(withContainer: false);

        await harness.SendIdsAsync("k", "a");

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Transport.CreateReceiverAsync(Billing, new Listener(null), CancellationToken.None));
    }

    [Fact]
    public async Task The_topology_names_the_event_hub_and_the_consumer_group()
    {
        await using var harness = new EventHubsHarness(o => o.Hub("orders", "shop-orders").ConsumerGroup("orders", "shipping", "ship"));
        ITransportTopology topology = harness.Transport;

        Assert.Equal<IEnumerable<EntityAccess>>([new(EntityRight.Send, "event hub", "shop-orders")], topology.DescribeSender(new SenderDescriptor { Route = "orders", Destination = "orders" }));
        Assert.Equal<IEnumerable<EntityAccess>>([new(EntityRight.Receive, "consumer group", "shop-orders/billing")], topology.DescribeReceiver(Billing));
        Assert.Equal<IEnumerable<EntityAccess>>([new(EntityRight.Receive, "consumer group", "shop-orders/ship")], topology.DescribeReceiver(Billing with { Subscription = "shipping" }));
    }

    private static async Task<EventHubsTopologyException> StartFailsAsync(EventHubsHarness harness, string consumer)
    {
        await using var receiver = await harness.Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = consumer, Source = "orders" }, new Listener(null), CancellationToken.None);
        return await Assert.ThrowsAsync<EventHubsTopologyException>(async () => await receiver.StartAsync(CancellationToken.None));
    }

    private static Task<EventHubsTopologyException> CheckFailsAsync(EventHubsHarness harness) =>
        Assert.ThrowsAsync<EventHubsTopologyException>(async () => await harness.Transport.CheckTopologyAsync(CancellationToken.None));
}
