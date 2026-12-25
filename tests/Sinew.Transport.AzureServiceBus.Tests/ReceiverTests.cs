using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Receiving, settlement, lock renewal and draining, against the in-memory fake namespace.</summary>
public sealed class ReceiverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceBusHarness Plain(Action<AzureServiceBusOptions>? configure = null, FakeTimeProvider? time = null)
    {
        var harness = new ServiceBusHarness(configure, time);
        harness.Broker.AddQueue("orders");
        return harness;
    }

    private static ValueTask<SettlementDecision> Decide(SettlementDecision decision) => new(decision);

    [Fact]
    public async Task A_delivery_carries_the_native_fields_headers_and_delivery_count()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders");
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id, subject: "order.placed", correlationId: "corr-1"));
        var received = await listener.NextAsync();

        Assert.Equal(id, received.NativeMessageId);
        Assert.Equal("order.placed", received.NativeSubject);
        Assert.Equal("corr-1", received.NativeCorrelationId);
        Assert.Equal("application/octet-stream", received.NativeContentType);
        Assert.Equal(id, received.Headers["ce_id"]);
        Assert.Equal(1, received.DeliveryCount);
        Assert.NotNull(received.EnqueuedAt);
    }

    [Fact]
    public async Task Application_properties_that_are_not_strings_become_invariant_text_headers()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders");
        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}")
        {
            MessageId = "m-1",
            ApplicationProperties = { ["count"] = 1234567L, ["ratio"] = 1.5d, ["flag"] = true, ["skipped"] = null! },
        });

        var received = await listener.NextAsync();

        Assert.Equal("1234567", received.Headers["count"]);
        Assert.Equal("1.5", received.Headers["ratio"]);
        Assert.Equal("True", received.Headers["flag"]);
        Assert.DoesNotContain("skipped", received.Headers.Keys);
    }

    [Fact]
    public async Task Timestamp_application_properties_become_round_trip_utc_text_so_no_precision_or_zone_is_lost()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders");
        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}")
        {
            MessageId = "m-1",
            ApplicationProperties =
            {
                ["utc"] = new DateTime(2026, 12, 5, 11, 30, 0, 123, DateTimeKind.Utc),
                ["offset"] = new DateTimeOffset(2026, 12, 5, 13, 30, 0, 123, TimeSpan.FromHours(2)),
            },
        });

        var received = await listener.NextAsync();

        Assert.Equal("2026-12-05T11:30:00.1230000Z", received.Headers["utc"]);
        Assert.Equal("2026-12-05T11:30:00.1230000Z", received.Headers["offset"]);
    }

    [Fact]
    public async Task Reject_dead_letters_the_message_with_the_reason_description_and_properties()
    {
        await using var harness = Plain();
        var details = new Dictionary<string, string> { ["exception"] = "InvalidOperationException" };
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Reject("UnknownContract", "no handler for orders.order-placed v1", details)));

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();
        await WaitUntilAsync(() => harness.Broker.Get("orders").DeadLetters().Length == 1);

        var dead = Assert.Single(harness.Broker.Get("orders").DeadLetters());
        Assert.Equal("UnknownContract", dead.DeadLetterReason);
        Assert.Equal("no handler for orders.order-placed v1", dead.DeadLetterDescription);
        Assert.Equal("InvalidOperationException", dead.DeadLetterProperties["exception"]);
    }

    [Fact]
    public async Task Reject_without_a_description_still_dead_letters_with_the_reason()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Reject("IdConflict")));

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();
        await WaitUntilAsync(() => harness.Broker.Get("orders").DeadLetters().Length == 1);

        Assert.Equal("IdConflict", Assert.Single(harness.Broker.Get("orders").DeadLetters()).DeadLetterReason);
    }

    [Fact]
    public async Task A_completed_message_is_removed_from_the_entity()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders");

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();
        await WaitUntilAsync(() => harness.Broker.Get("orders").Pending().Length == 0);

        Assert.Empty(harness.Broker.Get("orders").Pending());
        Assert.Empty(harness.Broker.Get("orders").DeadLetters());
    }

    [Fact]
    public async Task Retry_without_a_delay_abandons_the_message_and_it_returns_with_a_higher_delivery_count()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (env, _) => Decide(env.DeliveryCount == 1 ? SettlementDecision.RetryLater(null) : SettlementDecision.Complete));
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));
        var seen = await listener.NextAsync(2);

        Assert.Equal([1, 2], seen.Select(e => e.DeliveryCount));
        Assert.All(seen, e => Assert.Equal(id, ServiceBusHarness.IdOf(e)));
        Assert.Single(harness.Broker.Get("orders").Snapshot());
    }

    [Fact]
    public async Task Retry_with_a_delay_sends_a_scheduled_copy_under_a_new_message_id_and_completes_the_original()
    {
        await using var harness = Plain();
        var delay = TimeSpan.FromMilliseconds(300);
        var listener = await harness.ListenAsync("orders", (env, _) => Decide(env.DeliveryCount == 1 ? SettlementDecision.RetryLater(delay) : SettlementDecision.Complete));
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id, [9, 8, 7], subject: "s", correlationId: "c"));
        var first = await listener.NextAsync();
        var second = await listener.NextAsync();

        var all = harness.Broker.Get("orders").Snapshot();
        Assert.Equal(2, all.Count);
        Assert.NotEqual(all[0].MessageId, all[1].MessageId);
        Assert.Equal(id, all[1].Properties["sinew.origin-message-id"]);
        Assert.Equal(2, second.DeliveryCount);
        Assert.Equal(id, second.NativeMessageId);
        Assert.Equal(id, ServiceBusHarness.IdOf(second));
        Assert.Equal([9, 8, 7], second.Payload.ToArray());
        Assert.Equal("s", second.NativeSubject);
        Assert.Equal("c", second.NativeCorrelationId);
        Assert.Equal(1, first.DeliveryCount);
    }

    [Fact]
    public async Task The_delivery_count_keeps_growing_across_delayed_retries()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (env, _) => Decide(
            env.DeliveryCount < 3 ? SettlementDecision.RetryLater(TimeSpan.FromMilliseconds(50)) : SettlementDecision.Complete));

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var seen = await listener.NextAsync(3);

        Assert.Equal([1, 2, 3], seen.Select(e => e.DeliveryCount));
        Assert.All(seen, e => Assert.Equal(seen[0].NativeMessageId, e.NativeMessageId));
    }

    [Fact]
    public async Task A_handler_that_throws_abandons_the_message_so_it_is_redelivered_at_once()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (env, _) => env.DeliveryCount == 1
            ? throw new InvalidOperationException("crashed before settling")
            : Decide(SettlementDecision.Complete));

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var seen = await listener.NextAsync(2);

        Assert.Equal([1, 2], seen.Select(e => e.DeliveryCount));
    }

    [Fact]
    public async Task A_lost_lock_when_the_sink_settles_is_counted_and_does_not_stop_the_receiver()
    {
        await using var harness = Plain();
        using var lost = harness.Meters.Probe("sinew.consumer.lease.lost");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync("orders", async (env, ct) =>
        {
            if (ServiceBusHarness.IdOf(env) == first && env.DeliveryCount == 1)
            {
                harness.Broker.Get("orders").ExpireLock(env.NativeMessageId!);
                gate.TrySetResult();
            }

            return SettlementDecision.Complete;
        });

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(first));
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var seen = await listener.NextAsync(2);

        Assert.Equal(1, lost.Total);
        Assert.Equal(2, seen[1].DeliveryCount);
    }

    [Fact]
    public async Task A_deferred_message_is_settled_by_the_host_with_details_and_a_second_settlement_is_refused()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Deferred));
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var held = await listener.NextAsync();

        await held.Received.SettleAsync(SettlementDecision.Reject("Late", "settled by the host", new Dictionary<string, string> { ["k"] = "v" }), Ct);

        var dead = Assert.Single(harness.Broker.Get("orders").DeadLetters());
        Assert.Equal("Late", dead.DeadLetterReason);
        Assert.Equal("settled by the host", dead.DeadLetterDescription);
        Assert.Equal("v", dead.DeadLetterProperties["k"]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await held.Received.CompleteAsync(Ct));
    }

    [Fact]
    public async Task Settling_with_a_deferred_decision_is_refused()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Deferred));
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var held = await listener.NextAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () => await held.Received.SettleAsync(SettlementDecision.Deferred, Ct));
    }

    [Fact]
    public async Task A_deferred_message_keeps_its_slot_so_the_next_message_waits_for_the_host()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Deferred));
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()), ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var held = await listener.NextAsync();

        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromMilliseconds(300)));
        await held.Received.CompleteAsync(Ct);

        Assert.NotNull(await listener.NextAsync());
    }

    [Fact]
    public async Task No_more_than_max_in_flight_messages_are_handled_at_once()
    {
        await using var harness = Plain();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        }, maxInFlight: 2);

        await harness.SendAsync("orders", Enumerable.Range(0, 6).Select(_ => ServiceBusHarness.Envelope(ServiceBusHarness.NewId())).ToArray());
        await listener.NextAsync(2);
        await Task.Delay(200, Ct);
        var peakWhileBlocked = listener.PeakConcurrency;
        release.SetResult();
        await listener.NextAsync(4);

        Assert.Equal(2, peakWhileBlocked);
        Assert.Equal(2, listener.PeakConcurrency);
    }

    [Fact]
    public async Task The_lock_is_renewed_while_a_handler_runs()
    {
        var time = new FakeTimeProvider();
        await using var harness = Plain(o => o.LockRenewInterval = TimeSpan.FromSeconds(20), time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        for (var i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromSeconds(20));
            await WaitUntilAsync(() => harness.Client.Receivers.Sum(r => r.Renewals) > i);
        }

        release.SetResult();
        await WaitUntilAsync(() => harness.Broker.Get("orders").Pending().Length == 0);
        Assert.True(harness.Client.Receivers.Sum(r => r.Renewals) >= 3);
    }

    [Fact]
    public async Task The_handler_token_is_cancelled_when_the_lock_cannot_be_renewed_because_it_is_lost()
    {
        var time = new FakeTimeProvider();
        await using var harness = Plain(o => o.LockRenewInterval = TimeSpan.FromSeconds(20), time);
        using var lost = harness.Meters.Probe("sinew.consumer.lease.lost");
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return SettlementDecision.Complete;
        });
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));
        await listener.NextAsync();

        harness.Broker.Get("orders").ExpireLock(id);
        time.Advance(TimeSpan.FromSeconds(20));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, lost.Total);
    }

    [Fact]
    public async Task The_handler_token_is_cancelled_when_the_maximum_renewal_time_is_reached()
    {
        var time = new FakeTimeProvider();
        await using var harness = Plain(o =>
        {
            o.LockRenewInterval = TimeSpan.FromSeconds(20);
            o.MaxLockRenewal = TimeSpan.FromSeconds(50);
        }, time);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        for (var i = 0; i < 3 && !cancelled.Task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(20));
            await Task.Delay(50, Ct);
        }

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task The_host_can_renew_the_lock_of_a_deferred_message()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Deferred));
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var held = await listener.NextAsync();

        await held.Received.RenewLeaseAsync(Ct);

        Assert.Equal(1, harness.Client.Receivers.Sum(r => r.Renewals));
    }

    [Fact]
    public async Task Stopping_waits_for_a_handler_that_finishes_within_the_drain_time()
    {
        await using var harness = Plain();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(30)), Ct).AsTask();
        await Task.Delay(100, Ct);
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Empty(harness.Broker.Get("orders").Pending());
    }

    [Fact]
    public async Task Unfinished_messages_go_back_to_the_entity_at_once_when_the_drain_time_runs_out()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero), Ct);

        var pending = Assert.Single(harness.Broker.Get("orders").Pending());
        Assert.Equal(FakeState.Active, pending.State);
    }

    [Fact]
    public async Task Unfinished_messages_are_left_to_their_lock_when_the_drain_says_not_to_retry()
    {
        await using var harness = Plain();
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero, RetryUnfinished: false), Ct);

        Assert.Equal(FakeState.Locked, Assert.Single(harness.Broker.Get("orders").Pending()).State);
    }

    [Fact]
    public async Task A_failed_receive_is_retried_with_backoff_and_messages_arrive_afterwards()
    {
        await using var harness = Plain();
        harness.Broker.Get("orders").FailNextReceive = new ServiceBusException("link detached", ServiceBusFailureReason.ServiceCommunicationProblem);
        var listener = await harness.ListenAsync("orders");

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));

        Assert.NotNull(await listener.NextAsync());
    }

    [Fact]
    public async Task Disposing_a_started_receiver_returns_its_unfinished_message()
    {
        var harness = Plain();
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();

        await listener.Receiver.DisposeAsync();

        Assert.Equal(FakeState.Active, Assert.Single(harness.Broker.Get("orders").Pending()).State);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_after_a_stop_cancelled_during_the_drain_cancels_the_handler_returns_its_message_and_closes_the_receiver()
    {
        await using var harness = Plain();
        CancellationToken handlerToken = default;
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            handlerToken = ct;
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await listener.NextAsync();
        await CancelStopDuringDrainAsync(listener.Receiver);

        await listener.Receiver.DisposeAsync();

        Assert.True(handlerToken.IsCancellationRequested);
        Assert.Equal(FakeState.Active, Assert.Single(harness.Broker.Get("orders").Pending()).State);
        Assert.True(Assert.Single(harness.Client.Receivers).Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_message_that_arrives_after_the_drain_gave_up_is_returned_or_left_to_its_lock_and_is_not_handled(bool retryUnfinished)
    {
        await using var harness = Plain();
        var orders = harness.Broker.Get("orders");
        var listener = await harness.ListenAsync("orders", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        }, maxInFlight: 2);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var first = await listener.NextAsync();
        var arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        orders.HoldReceived = arrival.Task;
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        await WaitUntilAsync(() => orders.Pending().Count(m => m.State == FakeState.Locked) == 2);

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero, retryUnfinished), Ct).AsTask();
        await WaitUntilSettlingAsync(first, Assert.Single(harness.Client.Receivers));
        arrival.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var expected = retryUnfinished ? FakeState.Active : FakeState.Locked;
        Assert.Equal([expected, expected], orders.Pending().Select(m => m.State));
        Assert.Single(listener.Deliveries);
    }

    [Fact]
    public async Task Stopping_during_the_delayed_retry_of_a_subscription_returns_the_message_before_the_receiver_closes()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("order-events"));
        harness.Broker.AddTopic("order-events");
        var billing = harness.Broker.AddSubscription("order-events", "billing");
        var listener = await harness.ListenAsync("order-events", (_, _) => Decide(SettlementDecision.RetryLater(TimeSpan.FromMinutes(1))), consumer: "billing");
        await harness.SendAsync("order-events", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));
        var delivery = await listener.NextAsync();
        await WaitUntilSettlingAsync(delivery, Assert.Single(harness.Client.Receivers));
        var link = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        billing.HoldAbandon = link.Task;

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero), Ct).AsTask();
        // A stop that does not wait for the abandon ends here, with the receiver closed; one that waits needs the link.
        await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
        link.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(FakeState.Active, Assert.Single(billing.Pending()).State);
    }

    // A delivery that is being settled, by its handler or by the drain, no longer renews its lock when asked to.
    private static async Task WaitUntilSettlingAsync(IncomingEnvelope delivery, FakeReceiver receiver)
    {
        int before;
        do
        {
            await Task.Yield();
            Ct.ThrowIfCancellationRequested();
            before = receiver.Renewals;
            await delivery.Received.RenewLeaseAsync(Ct);
        }
        while (receiver.Renewals > before);
    }

    private static async Task CancelStopDuringDrainAsync(IReceiver receiver)
    {
        using var shutdown = new CancellationTokenSource();
        var stopping = receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(5)), shutdown.Token).AsTask();
        Assert.False(stopping.IsCompleted);
        await shutdown.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(5, guard.Token);
        }
    }
}
