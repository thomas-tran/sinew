using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Per-key ordering with sessions: the session ID is the ordering key, one message of a session is handled at a time.</summary>
public sealed class SessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceBusHarness Sessions(Action<AzureServiceBusOptions>? configure = null, FakeTimeProvider? time = null)
    {
        var harness = new ServiceBusHarness(o =>
        {
            o.Queue("orders", requiresSession: true);
            configure?.Invoke(o);
        }, time);
        harness.Broker.AddQueue("orders", requiresSession: true);
        return harness;
    }

    private static ValueTask<SettlementDecision> Decide(SettlementDecision decision) => new(decision);

    [Fact]
    public async Task Messages_of_one_session_are_handled_one_at_a_time_in_the_order_they_were_sent()
    {
        await using var harness = Sessions();
        var ids = Enumerable.Range(0, 8).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await Task.Delay(5, Ct);
            return SettlementDecision.Complete;
        }, maxInFlight: 4, ordered: true);

        await harness.SendAsync("orders", ids.Select(id => ServiceBusHarness.Envelope(id, orderingKey: "order-1")).ToArray());
        var seen = await listener.NextAsync(ids.Length);

        Assert.Equal(ids, seen.Select(ServiceBusHarness.IdOf));
        Assert.Equal(1, listener.PeakConcurrency);
    }

    [Fact]
    public async Task Different_sessions_are_handled_at_the_same_time_up_to_max_in_flight_each_in_order()
    {
        await using var harness = Sessions();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        }, maxInFlight: 2, ordered: true);
        var a = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var b = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();

        await harness.SendAsync("orders", a.Concat(b).Select((id, i) => ServiceBusHarness.Envelope(id, orderingKey: i < 3 ? "a" : "b")).ToArray());
        await listener.NextAsync(2);
        await Task.Delay(200, Ct);
        var peakWhileBlocked = listener.PeakConcurrency;
        release.SetResult();
        await listener.NextAsync(4);

        Assert.Equal(2, peakWhileBlocked);
        var order = listener.Ids;
        Assert.Equal(a, order.Where(a.Contains));
        Assert.Equal(b, order.Where(b.Contains));
    }

    [Fact]
    public async Task A_delayed_retry_in_a_session_keeps_the_session_id_and_the_message_stays_ahead_of_none_it_was_before()
    {
        await using var harness = Sessions();
        var listener = await harness.ListenAsync("orders", (env, _) => Decide(
            env.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromMilliseconds(100)) : SettlementDecision.Complete), ordered: true);
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id, orderingKey: "k"));
        var seen = await listener.NextAsync(2);

        Assert.Equal([1, 2], seen.Select(e => e.DeliveryCount));
        Assert.All(harness.Broker.Get("orders").Snapshot(), m => Assert.Equal("k", m.SessionId));
    }

    [Fact]
    public async Task Reject_in_a_session_dead_letters_with_reason_and_description()
    {
        await using var harness = Sessions();
        var listener = await harness.ListenAsync("orders", (_, _) => Decide(SettlementDecision.Reject("Bad", "why")), ordered: true);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        await listener.NextAsync();
        await WaitUntilAsync(() => harness.Broker.Get("orders").DeadLetters().Length == 1);

        var dead = Assert.Single(harness.Broker.Get("orders").DeadLetters());
        Assert.Equal("Bad", dead.DeadLetterReason);
        Assert.Equal("why", dead.DeadLetterDescription);
    }

    [Fact]
    public async Task The_session_lock_not_the_message_lock_is_renewed_while_a_handler_runs()
    {
        var time = new FakeTimeProvider();
        await using var harness = Sessions(o => o.LockRenewInterval = TimeSpan.FromSeconds(20), time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("orders", async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        }, ordered: true);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        await listener.NextAsync();

        time.Advance(TimeSpan.FromSeconds(20));
        await WaitUntilAsync(() => harness.Client.SessionReceivers.Sum(r => r.SessionRenewals) >= 1);

        release.SetResult();
        await WaitUntilAsync(() => harness.Broker.Get("orders").Pending().Length == 0);
    }

    [Fact]
    public async Task The_handler_token_is_cancelled_and_the_loss_counted_when_the_session_lock_is_lost()
    {
        var time = new FakeTimeProvider();
        await using var harness = Sessions(o => o.LockRenewInterval = TimeSpan.FromSeconds(20), time);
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
        }, ordered: true);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        await listener.NextAsync();

        harness.Broker.Get("orders").ExpireSessionLock("k");
        time.Advance(TimeSpan.FromSeconds(20));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, lost.Total);
    }

    [Fact]
    public async Task Settling_on_a_session_receiver_the_client_closed_is_counted_as_a_lost_lock_and_the_message_returns()
    {
        await using var harness = Sessions();
        using var lost = harness.Meters.Probe("sinew.consumer.lease.lost");
        var listener = await harness.ListenAsync("orders", (env, _) =>
        {
            if (env.DeliveryCount == 1)
            {
                harness.Client.SessionReceivers[^1].LoseLock();
            }

            return Decide(SettlementDecision.Complete);
        }, ordered: true);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        var seen = await listener.NextAsync(2);

        Assert.Equal(1, lost.Total);
        Assert.Equal([1, 2], seen.Select(e => e.DeliveryCount));
    }

    [Fact]
    public async Task The_host_settling_on_a_session_receiver_the_client_closed_does_not_see_an_exception()
    {
        await using var harness = Sessions();
        var settled = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await harness.ListenAsync("orders", async (env, _) =>
        {
            if (env.DeliveryCount > 1)
            {
                return SettlementDecision.Complete;
            }

            harness.Client.SessionReceivers[^1].LoseLock();
            settled.TrySetResult(await Record.ExceptionAsync(async () => await env.Received!.CompleteAsync(Ct)));
            return SettlementDecision.Deferred;
        }, ordered: true);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));

        Assert.Null(await settled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }

    [Fact]
    public async Task The_handler_token_is_cancelled_at_the_next_renewal_when_the_client_closed_the_session_receiver()
    {
        var time = new FakeTimeProvider();
        await using var harness = Sessions(o => o.LockRenewInterval = TimeSpan.FromSeconds(20), time);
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
        }, ordered: true);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        await listener.NextAsync();

        harness.Client.SessionReceivers[^1].LoseLock();
        time.Advance(TimeSpan.FromSeconds(20));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, lost.Total);
    }

    [Fact]
    public async Task A_session_that_goes_quiet_is_released_so_another_session_can_be_served()
    {
        await using var harness = Sessions();
        var listener = await harness.ListenAsync("orders", maxInFlight: 1, ordered: true);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "a"));
        await listener.NextAsync();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "b"));

        Assert.NotNull(await listener.NextAsync());
    }

    [Fact]
    public async Task A_session_entity_is_used_with_sessions_even_when_the_subscription_does_not_ask_for_ordering()
    {
        await using var harness = Sessions();
        var listener = await harness.ListenAsync("orders", ordered: false);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));

        Assert.NotNull(await listener.NextAsync());
        Assert.NotEmpty(harness.Client.SessionReceivers);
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
