using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus.Administration;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>Per-key ordering with real sessions on the emulator. Skipped unless the emulator is available.</summary>
[Trait("Category", "Integration")]
public sealed class EmulatorSessionTests(ServiceBusEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EmulatorHarness Sessions(string queue, Action<AzureServiceBusOptions>? configure = null) =>
        EmulatorHarness.Create(emulator, o =>
        {
            o.Queue("keyed", queue, requiresSession: true);
            configure?.Invoke(o);
        }, queue);

    [Fact]
    public async Task Messages_of_each_key_arrive_in_the_order_sent_while_different_keys_run_in_parallel()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        await using var harness = Sessions(queue);
        var keys = new[] { "a", "b", "c" };
        var ids = keys.ToDictionary(k => k, _ => Enumerable.Range(0, 8).Select(_ => ServiceBusHarness.NewId()).ToArray());
        var listener = await harness.ListenAsync("keyed", async (_, _) =>
        {
            await Task.Delay(50, Ct);
            return SettlementDecision.Complete;
        }, maxInFlight: 3, ordered: true);

        // Interleaved on the way in, so only the session keeps each key's order.
        var batch = Enumerable.Range(0, 8).SelectMany(i => keys.Select(k => ServiceBusHarness.Envelope(ids[k][i], orderingKey: k))).ToArray();
        await harness.SendAsync("keyed", batch);
        await listener.NextAsync(batch.Length);

        foreach (var key in keys)
        {
            Assert.Equal(ids[key], listener.Ids.Where(ids[key].Contains));
        }

        Assert.InRange(listener.PeakConcurrency, 2, 3);
    }

    [Fact]
    public async Task A_message_without_an_ordering_key_is_refused_before_it_is_sent()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        await using var harness = Sessions(queue);
        var sender = await harness.SenderAsync("keyed", ordered: true);

        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await sender.SendBatchAsync(new[] { ServiceBusHarness.Envelope(ServiceBusHarness.NewId()) }, Ct));

        Assert.Contains("ordering key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retry_in_a_session_returns_the_same_message_before_the_next_one_of_that_key()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        await using var harness = Sessions(queue);
        var ids = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var listener = await harness.ListenAsync("keyed", (env, _) => new ValueTask<SettlementDecision>(
            env.DeliveryCount == 1 && ServiceBusHarness.IdOf(env) == ids[0] ? SettlementDecision.RetryLater(null) : SettlementDecision.Complete), ordered: true);

        await harness.SendAsync("keyed", ids.Select(id => ServiceBusHarness.Envelope(id, orderingKey: "k")).ToArray());
        await listener.NextAsync(4);

        Assert.Equal([ids[0], ids[0], ids[1], ids[2]], listener.Ids);
        Assert.Equal([1, 2, 1, 1], listener.Deliveries.Select(d => d.DeliveryCount));
    }

    [Fact]
    public async Task A_delayed_retry_in_a_session_holds_the_session_so_later_messages_of_the_key_wait()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        await using var harness = Sessions(queue);
        var ids = Enumerable.Range(0, 2).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var listener = await harness.ListenAsync("keyed", (env, _) => new ValueTask<SettlementDecision>(
            env.DeliveryCount == 1 && ServiceBusHarness.IdOf(env) == ids[0] ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(2)) : SettlementDecision.Complete), ordered: true);

        await harness.SendAsync("keyed", ids.Select(id => ServiceBusHarness.Envelope(id, orderingKey: "k")).ToArray());
        await listener.NextAsync(3);

        Assert.Equal([ids[0], ids[0], ids[1]], listener.Ids);
    }

    [Fact]
    public async Task A_session_handler_longer_than_the_session_lock_keeps_the_session_because_the_session_lock_is_renewed()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        await using var harness = Sessions(queue, o =>
        {
            o.LockDuration = TimeSpan.FromSeconds(6);
            o.LockRenewInterval = TimeSpan.FromSeconds(2);
        });
        var first = ServiceBusHarness.NewId();
        var second = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync("keyed", async (env, ct) =>
        {
            if (ServiceBusHarness.IdOf(env) == first)
            {
                await Task.Delay(TimeSpan.FromSeconds(13), ct);
            }

            return SettlementDecision.Complete;
        }, ordered: true);

        await harness.SendAsync("keyed", ServiceBusHarness.Envelope(first, orderingKey: "k"), ServiceBusHarness.Envelope(second, orderingKey: "k"));
        await listener.NextAsync(2);

        Assert.Equal([first, second], listener.Ids);
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task The_host_settling_after_the_session_lock_ran_out_does_not_see_an_exception_and_the_message_returns()
    {
        var queue = ServiceBusEmulatorFixture.NewName("sessions");
        // The queue's lock is shorter than the transport's renewal interval, so it runs out while the handler works.
        await using var harness = Sessions(queue, o => o.Topology = ServiceBusTopologyMode.ExistingUnchecked);
        await harness.Admin.CreateQueueAsync(new CreateQueueOptions(queue) { RequiresSession = true, LockDuration = TimeSpan.FromSeconds(5) }, Ct);
        var settled = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync("keyed", async (env, ct) =>
        {
            if (env.DeliveryCount > 1)
            {
                return SettlementDecision.Complete;
            }

            await Task.Delay(TimeSpan.FromSeconds(7), ct);
            settled.TrySetResult(await Record.ExceptionAsync(async () => await env.Received!.CompleteAsync(ct)));
            return SettlementDecision.Deferred;
        }, ordered: true);

        await harness.SendAsync("keyed", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "k"));
        var seen = await listener.NextAsync(2);

        Assert.Null(await settled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal([1, 2], seen.Select(e => e.DeliveryCount));
    }
}
