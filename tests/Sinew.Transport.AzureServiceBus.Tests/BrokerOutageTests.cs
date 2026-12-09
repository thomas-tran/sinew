using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>
/// Failure matrix, broker outage: the namespace is unreachable for sends and for receives, then comes back. Against the fake namespace,
/// whose <c>Outage</c> switch makes every operation fail the way an unreachable service does. The expected outcome: no message is lost
/// or duplicated, and the receiver needs no restart.
/// </summary>
public sealed class BrokerOutageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceBusException Unreachable() => new("The service is unreachable.", ServiceBusFailureReason.ServiceCommunicationProblem);

    [Fact]
    public async Task A_send_during_an_outage_fails_for_the_whole_batch_and_stores_nothing_and_the_same_batch_sends_after_it()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");
        var orders = harness.Broker.Get("orders");
        var ids = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var batch = ids.Select(id => ServiceBusHarness.Envelope(id)).ToArray();
        var listener = await harness.ListenAsync("orders");
        orders.Outage = Unreachable();

        var error = await Assert.ThrowsAsync<SendBatchException>(async () => await harness.SendAsync("orders", batch));
        var heldDuringOutage = orders.Snapshot().Count;
        orders.Outage = null;
        await harness.SendAsync("orders", batch);
        var delivered = await listener.NextAsync(3);

        Assert.Equal([0, 1, 2], error.FailedIndexes);
        Assert.Equal(0, heldDuringOutage);
        Assert.Equal(ids, delivered.Select(ServiceBusHarness.IdOf));
    }

    [Fact]
    public async Task A_receiver_that_cannot_reach_the_namespace_leaves_the_message_on_the_queue_and_delivers_it_once_after_the_outage()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");
        var orders = harness.Broker.Get("orders");
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));
        orders.Outage = Unreachable();
        var listener = await harness.ListenAsync("orders");

        var deliveredDuringOutage = await listener.ReceivesWithinAsync(TimeSpan.FromMilliseconds(300));
        var stateDuringOutage = Assert.Single(orders.Snapshot()).State;
        orders.Outage = null;
        var delivered = await listener.NextAsync();

        Assert.False(deliveredDuringOutage);
        Assert.Equal(FakeState.Active, stateDuringOutage);
        Assert.Equal(id, ServiceBusHarness.IdOf(delivered));
        Assert.Equal(1, delivered.DeliveryCount);
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task An_outage_that_starts_while_a_message_is_being_handled_leaves_it_locked_then_redelivered_and_the_receiver_keeps_going()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");
        var orders = harness.Broker.Get("orders");
        var first = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync("orders", (env, _) =>
        {
            if (env.DeliveryCount == 1)
            {
                orders.Outage = Unreachable();
            }

            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        });

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(first));
        await listener.NextAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        orders.Outage = null;
        orders.ExpireLock(first);
        var redelivered = await listener.NextAsync();

        Assert.Equal(first, ServiceBusHarness.IdOf(redelivered));
        Assert.Equal(2, redelivered.DeliveryCount);
        Assert.Empty(orders.DeadLetters());
    }
}
