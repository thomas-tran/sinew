using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Failure matrix: the broker is unreachable at the moment the receiver settles a message.</summary>
public sealed class SettlementFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(SettlementKind.Complete)]
    [InlineData(SettlementKind.RetryLater)]
    [InlineData(SettlementKind.Reject)]
    public async Task A_broker_outage_while_settling_leaves_the_message_locked_until_the_lock_runs_out_and_the_receiver_keeps_going(SettlementKind kind)
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");
        var orders = harness.Broker.Get("orders");
        var first = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync("orders", (env, _) =>
        {
            // Only the first delivery of the first message meets the outage and the decision under test; everything after completes.
            if (ServiceBusHarness.IdOf(env) != first || env.DeliveryCount > 1)
            {
                return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
            }

            orders.FailNextSettle = new ServiceBusException("The service is busy.", ServiceBusFailureReason.ServiceBusy);
            return new ValueTask<SettlementDecision>(kind switch
            {
                SettlementKind.Reject => SettlementDecision.Reject("Poison"),
                SettlementKind.RetryLater => SettlementDecision.RetryLater(null),
                _ => SettlementDecision.Complete,
            });
        });

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(first));
        await listener.NextAsync();
        await WaitUntilAsync(() => orders.FailNextSettle is null);

        // The settlement never reached the broker, so the message is still locked: nobody else gets it and nothing was lost.
        var held = Assert.Single(orders.Snapshot());
        Assert.Equal(FakeState.Locked, held.State);
        Assert.Empty(orders.DeadLetters());

        // The lock runs out, as it does on the real service, and the same message comes back with a higher delivery count.
        orders.ExpireLock(first);
        var redelivered = await listener.NextAsync();

        Assert.Equal(first, ServiceBusHarness.IdOf(redelivered));
        Assert.Equal(2, redelivered.DeliveryCount);

        // The receiver survived: a later message is delivered.
        var second = ServiceBusHarness.NewId();
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(second));
        var next = await listener.NextAsync();
        Assert.Equal(second, ServiceBusHarness.IdOf(next));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        while (!condition())
        {
            await ticker.WaitForNextTickAsync(guard.Token);
        }
    }
}
