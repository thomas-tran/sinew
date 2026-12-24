using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Ordering;

/// <summary>
/// Messages of one ordering key are handled one at a time in the order they arrive; other keys run beside them. A message that is
/// retried keeps its place: the key waits for it, in this process, instead of handing the message back to the broker where a later
/// message could overtake it.
/// </summary>
public class OrderedMessageSinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);

    /// <summary>The inner sink: records what started and finished and lets each message be held, failed or completed by the test.</summary>
    private sealed class ScriptedInner : IMessageSink
    {
        private readonly ConcurrentDictionary<string, string> _names = new();
        private readonly Channel<string> _started = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _log = new();

        public Func<string, int, CancellationToken, ValueTask<SettlementDecision>> Script { get; set; } = (_, _, _) => new(SettlementDecision.Complete);

        public IReadOnlyList<string> Log => _log.ToArray();

        public void Name(string id, string name) => _names[id] = name;

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var name = _names[CollectingSink.IdOf(envelope)];
            _log.Enqueue("start " + name + "#" + envelope.DeliveryCount);
            _started.Writer.TryWrite(name);
            var decision = await Script(name, envelope.DeliveryCount, ct);
            _log.Enqueue("end " + name + "#" + envelope.DeliveryCount + " " + decision.Kind);
            return decision;
        }

        public async Task<string> NextStartAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _started.Reader.ReadAsync(guard.Token);
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ShopHarness _shop = new();

        public Rig(TimeSpan? fallbackDelay = null)
        {
            Sink = new OrderedMessageSink(Inner, CloudEventsWireProfile.Instance, _shop.Time, fallbackDelay ?? TimeSpan.FromSeconds(1), RenewInterval, "inventory", _shop.Meters);
        }

        public ScriptedInner Inner { get; } = new();

        public OrderedMessageSink Sink { get; }

        public ShopHarness Shop => _shop;

        public IncomingEnvelope Message(string name, string? key, string? tenant = null, IReceivedMessage? received = null)
        {
            var message = _shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), name, 1), new StageOptions { OrderingKey = key, Tenant = tenant });
            Inner.Name(message.Header.Id, name);
            return new IncomingEnvelope
            {
                Headers = CloudEventsHeaders.Write(message.Header),
                Payload = message.Payload,
                DeliveryCount = 1,
                Received = received ?? new NoOpReceived(),
            };
        }

        public Task<SettlementDecision> Send(IncomingEnvelope envelope, CancellationToken? ct = null) => Sink.OnMessageAsync(envelope, ct ?? Ct).AsTask();

        public ValueTask DisposeAsync() => _shop.DisposeAsync();
    }

    private sealed class NoOpReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    /// <summary>A handler gate: the message with this name does not return until the test opens it.</summary>
    private static Func<string, int, CancellationToken, ValueTask<SettlementDecision>> Hold(Dictionary<string, TaskCompletionSource> gates) =>
        async (name, _, _) =>
        {
            if (gates.TryGetValue(name, out var gate))
            {
                await gate.Task;
            }

            return SettlementDecision.Complete;
        };

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The same message as the broker delivers it again: the delivery count is what the broker counted, bounces included.</summary>
    private static IncomingEnvelope Redelivered(IncomingEnvelope source, int deliveryCount) => new()
    {
        Headers = source.Headers,
        Payload = source.Payload,
        DeliveryCount = deliveryCount,
        Received = source.Received,
    };

    private sealed class RetryOnce(List<string?> routingKeys) : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            routingKeys.Add(envelope.NativeRoutingKey);
            return new(envelope.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.Zero) : SettlementDecision.Complete);
        }
    }

    [Fact]
    public async Task A_retry_in_place_keeps_the_routing_key()
    {
        await using var rig = new Rig();
        var seen = new List<string?>();
        var sink = new OrderedMessageSink(new RetryOnce(seen), CloudEventsWireProfile.Instance, rig.Shop.Time, TimeSpan.Zero, RenewInterval, "inventory", rig.Shop.Meters);
        var source = rig.Message("a", "k");

        await sink.OnMessageAsync(
            new IncomingEnvelope { Headers = source.Headers, Payload = source.Payload, DeliveryCount = 1, NativeRoutingKey = "devices.pump-7.temperature", Received = source.Received }, Ct);

        Assert.Equal(["devices.pump-7.temperature", "devices.pump-7.temperature"], seen);
    }

    [Fact]
    public async Task Messages_of_one_key_are_handled_one_at_a_time_in_arrival_order()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate(), ["b"] = Gate() };
        rig.Inner.Script = Hold(gates);

        var a = rig.Send(rig.Message("a", "k"));
        var b = rig.Send(rig.Message("b", "k"));
        var c = rig.Send(rig.Message("c", "k"));
        Assert.Equal("a", await rig.Inner.NextStartAsync());

        // b and c are in the sink and already past the transport; neither may start while a runs.
        Assert.Equal(["start a#1"], rig.Inner.Log);

        gates["a"].SetResult();
        Assert.Equal("b", await rig.Inner.NextStartAsync());
        gates["b"].SetResult();
        Assert.Equal("c", await rig.Inner.NextStartAsync());
        await Task.WhenAll(a, b, c);

        Assert.Equal(["start a#1", "end a#1 Complete", "start b#1", "end b#1 Complete", "start c#1", "end c#1 Complete"], rig.Inner.Log);
    }

    [Fact]
    public async Task Messages_of_different_keys_run_at_the_same_time()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate(), ["b"] = Gate() };
        rig.Inner.Script = Hold(gates);

        var a = rig.Send(rig.Message("a", "k1"));
        var b = rig.Send(rig.Message("b", "k2"));
        var started = new[] { await rig.Inner.NextStartAsync(), await rig.Inner.NextStartAsync() };

        Assert.Equal(["a", "b"], started.Order());
        gates["a"].SetResult();
        gates["b"].SetResult();
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task Messages_without_an_ordering_key_are_not_serialized()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate(), ["b"] = Gate() };
        rig.Inner.Script = Hold(gates);

        var a = rig.Send(rig.Message("a", null));
        var b = rig.Send(rig.Message("b", null));
        await rig.Inner.NextStartAsync();
        await rig.Inner.NextStartAsync();

        gates["a"].SetResult();
        gates["b"].SetResult();
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task The_same_key_of_two_tenants_is_two_keys()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate(), ["b"] = Gate() };
        rig.Inner.Script = Hold(gates);

        var a = rig.Send(rig.Message("a", "k", "tenant-1"));
        var b = rig.Send(rig.Message("b", "k", "tenant-2"));
        await rig.Inner.NextStartAsync();
        await rig.Inner.NextStartAsync();

        gates["a"].SetResult();
        gates["b"].SetResult();
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task A_retry_keeps_the_key_parked_behind_the_failed_message_and_the_message_is_retried_here()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, attempt, _) => new(name == "a" && attempt < 3
            ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(2))
            : SettlementDecision.Complete);

        var a = rig.Send(rig.Message("a", "k"));
        var b = rig.Send(rig.Message("b", "k"));
        Assert.Equal("a", await rig.Inner.NextStartAsync());

        // b must wait for a's second attempt; it does not start while a is waiting out its delay.
        Assert.Equal(["start a#1", "end a#1 RetryLater"], rig.Inner.Log);
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(2));
        await WaitForLog(rig, "end a#2 RetryLater");
        Assert.DoesNotContain("start b#1", rig.Inner.Log);
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(2));

        var decisions = await Task.WhenAll(a, b);

        // The broker is never asked to redeliver: the transport only sees the final decision.
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(
            ["start a#1", "end a#1 RetryLater", "start a#2", "end a#2 RetryLater", "start a#3", "end a#3 Complete", "start b#1", "end b#1 Complete"],
            rig.Inner.Log);
    }

    [Fact]
    public async Task A_retry_without_a_delay_waits_the_fallback_delay()
    {
        await using var rig = new Rig(fallbackDelay: TimeSpan.FromSeconds(5));
        rig.Inner.Script = (_, attempt, _) => new(attempt < 2 ? SettlementDecision.RetryLater(null) : SettlementDecision.Complete);

        var a = rig.Send(rig.Message("a", "k"));
        await WaitForLog(rig, "end a#1 RetryLater");
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(a.IsCompleted);
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(SettlementKind.Complete, (await a).Kind);
        Assert.Contains("start a#2", rig.Inner.Log);
    }

    [Fact]
    public async Task A_reject_releases_the_key_and_the_next_message_runs()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, _, _) => new(name == "a" ? SettlementDecision.Reject("Bad") : SettlementDecision.Complete);

        var a = rig.Send(rig.Message("a", "k"));
        var b = rig.Send(rig.Message("b", "k"));
        var decisions = await Task.WhenAll(a, b);

        Assert.Equal([SettlementKind.Reject, SettlementKind.Complete], decisions.Select(d => d.Kind));
    }

    [Fact]
    public async Task Retries_of_the_head_message_count_as_deliveries_so_the_failure_policy_can_give_up()
    {
        await using var rig = new Rig();
        var seen = new List<int>();
        rig.Inner.Script = (name, attempt, _) =>
        {
            if (name == "a")
            {
                seen.Add(attempt);
            }

            return new(name == "a" && attempt < 4 ? SettlementDecision.RetryLater(TimeSpan.Zero) : name == "a" ? SettlementDecision.Reject("RetriesExhausted") : SettlementDecision.Complete);
        };

        var decisions = await Task.WhenAll(rig.Send(rig.Message("a", "k")), rig.Send(rig.Message("b", "k")));

        Assert.Equal([1, 2, 3, 4], seen);
        Assert.Equal([SettlementKind.Reject, SettlementKind.Complete], decisions.Select(d => d.Kind));
    }

    [Fact]
    public async Task When_the_message_ahead_fails_with_an_exception_the_messages_queued_behind_it_are_sent_back_untouched()
    {
        await using var rig = new Rig();
        var gate = Gate();
        rig.Inner.Script = async (name, _, _) =>
        {
            if (name == "a")
            {
                await gate.Task;
                throw new InvalidOperationException("policy store down");
            }

            return SettlementDecision.Complete;
        };

        var a = rig.Send(rig.Message("a", "k"));
        await rig.Inner.NextStartAsync();
        var b = rig.Send(rig.Message("b", "k"));
        var c = rig.Send(rig.Message("c", "k"));
        gate.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => a);

        // The broker redelivers all three, in order. If b ran now it would overtake a.
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => b);
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => c);
        Assert.Equal(["start a#1"], rig.Inner.Log.Where(l => l.StartsWith("start", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_message_that_arrives_before_the_failed_one_is_redelivered_is_sent_back_and_the_failed_one_goes_first()
    {
        await using var rig = new Rig();
        var failOnce = true;
        rig.Inner.Script = (name, _, _) =>
        {
            if (name == "a" && failOnce)
            {
                failOnce = false;
                throw new InvalidOperationException("boom");
            }

            return new(SettlementDecision.Complete);
        };
        var a = rig.Message("a", "k");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Send(a));

        // b was already queued at the broker and arrives first. Running it now would put it ahead of a.
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(rig.Message("b", "k")));
        Assert.Equal(1, rig.Sink.FaultedKeys);
        var redelivered = await rig.Send(a);
        var b = await rig.Send(rig.Message("b2", "k"));

        Assert.Equal(SettlementKind.Complete, redelivered.Kind);
        Assert.Equal(SettlementKind.Complete, b.Kind);
        Assert.Equal(0, rig.Sink.FaultedKeys);
    }

    [Fact]
    public async Task A_message_sent_back_unhandled_is_not_counted_as_a_delivery_when_it_runs()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, _, _) => name == "a" ? throw new InvalidOperationException("boom") : new(SettlementDecision.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Send(rig.Message("a", "k")));
        var b = rig.Message("b", "k");

        // b is bounced twice while a is awaited, so the broker has now delivered it three times without a handler ever seeing it.
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(b));
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(Redelivered(b, 2)));
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(31));
        await rig.Send(Redelivered(b, 3));

        Assert.Contains("start b#1", rig.Inner.Log);
    }

    [Fact]
    public async Task A_message_queued_behind_a_failure_is_not_counted_for_the_delivery_it_was_sent_back_from()
    {
        await using var rig = new Rig();
        var gate = Gate();
        rig.Inner.Script = async (name, _, _) =>
        {
            if (name == "a")
            {
                await gate.Task;
                throw new InvalidOperationException("policy store down");
            }

            return SettlementDecision.Complete;
        };
        var a = rig.Send(rig.Message("a", "k"));
        await rig.Inner.NextStartAsync();
        var b = rig.Message("b", "k");
        var queued = rig.Send(b);
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => a);
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => queued);
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(31));

        await rig.Send(Redelivered(b, 2));

        Assert.Contains("start b#1", rig.Inner.Log);
    }

    [Fact]
    public async Task A_message_that_is_not_sent_back_keeps_the_broker_s_delivery_count()
    {
        await using var rig = new Rig();

        await rig.Send(Redelivered(rig.Message("a", "k"), 4));

        Assert.Contains("start a#4", rig.Inner.Log);
    }

    [Fact]
    public async Task What_the_sink_remembers_about_a_message_is_dropped_when_it_settles_and_when_it_is_old()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, _, _) => name == "a" ? throw new InvalidOperationException("boom") : new(SettlementDecision.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Send(rig.Message("a", "k")));
        var settled = rig.Message("b", "k");
        var gone = rig.Message("c", "k");
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(settled));
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(gone));
        Assert.Equal(2, rig.Sink.BouncedMessages);

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(31));
        await rig.Send(Redelivered(settled, 2));
        Assert.Equal(1, rig.Sink.BouncedMessages);

        rig.Shop.Time.Advance(TimeSpan.FromHours(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Send(rig.Message("a", "k2")));
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => rig.Send(rig.Message("d", "k2")));
        Assert.Equal(1, rig.Sink.BouncedMessages);
    }

    [Fact]
    public async Task The_hold_ends_when_the_failed_message_does_not_come_back_in_time()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, _, _) => name == "a" ? throw new InvalidOperationException("boom") : new(SettlementDecision.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Send(rig.Message("a", "k")));

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(31));
        var decision = await rig.Send(rig.Message("b", "k"));

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(0, rig.Sink.FaultedKeys);
    }

    [Fact]
    public async Task A_waiting_message_whose_token_is_cancelled_throws_and_the_key_is_released()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate() };
        rig.Inner.Script = Hold(gates);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var a = rig.Send(rig.Message("a", "k"));
        await rig.Inner.NextStartAsync();
        var b = rig.Send(rig.Message("b", "k"), cts.Token);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        gates["a"].SetResult();
        await a;

        Assert.Equal(0, rig.Sink.ActiveKeys);
    }

    [Fact]
    public async Task Cancellation_while_a_retry_waits_throws_and_nothing_further_runs_for_the_key()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (_, _, _) => new(SettlementDecision.RetryLater(TimeSpan.FromMinutes(5)));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var a = rig.Send(rig.Message("a", "k"), cts.Token);
        await rig.Inner.NextStartAsync();
        var b = rig.Send(rig.Message("b", "k"));

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => b);
        Assert.DoesNotContain("start b#1", rig.Inner.Log);
        Assert.Equal(0, rig.Sink.ActiveKeys);
    }

    [Fact]
    public async Task Keys_with_nothing_in_flight_leave_no_state_behind()
    {
        await using var rig = new Rig();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => rig.Send(rig.Message("m" + i, "key-" + (i % 5)))));

        Assert.Equal(0, rig.Sink.ActiveKeys);
    }

    [Fact]
    public async Task A_message_the_profile_cannot_read_goes_straight_to_the_consumer()
    {
        await using var rig = new Rig();
        rig.Inner.Name("", "garbage");
        var garbage = new IncomingEnvelope { Headers = new Dictionary<string, string>(), Payload = new byte[] { 1 }, Received = new NoOpReceived() };
        var seen = false;
        var sink = new OrderedMessageSink(new Probe(() => seen = true), CloudEventsWireProfile.Instance, rig.Shop.Time, TimeSpan.FromSeconds(1), RenewInterval, "inventory");

        await sink.OnMessageAsync(garbage, Ct);

        Assert.True(seen);
    }

    private sealed class Probe(Action onMessage) : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            onMessage();
            return new(SettlementDecision.Complete);
        }
    }

    private sealed class SignalingReceived : IReceivedMessage
    {
        private readonly Channel<bool> _renewed = Channel.CreateUnbounded<bool>();

        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct)
        {
            _renewed.Writer.TryWrite(true);
            return default;
        }

        public async Task NextRenewalAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _renewed.Reader.ReadAsync(guard.Token);
        }
    }

    [Fact]
    public async Task Leases_are_renewed_while_a_message_waits_behind_its_key_and_while_it_waits_out_a_retry_delay()
    {
        await using var rig = new Rig();
        var gates = new Dictionary<string, TaskCompletionSource> { ["a"] = Gate() };
        rig.Inner.Script = Hold(gates);
        var waiting = new SignalingReceived();
        var a = rig.Send(rig.Message("a", "k"));
        await rig.Inner.NextStartAsync();
        var b = rig.Send(rig.Message("b", "k", received: waiting));

        rig.Shop.Time.Advance(RenewInterval);
        await waiting.NextRenewalAsync();

        gates["a"].SetResult();
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task Waiting_and_retrying_are_counted_and_timed()
    {
        await using var rig = new Rig();
        rig.Inner.Script = (name, attempt, _) => new(name == "a" && attempt < 2 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(3)) : SettlementDecision.Complete);
        var a = rig.Send(rig.Message("a", "k"));
        var b = rig.Send(rig.Message("b", "k"));
        await WaitForLog(rig, "end a#1 RetryLater");

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(3));
        await Task.WhenAll(a, b);

        Assert.Equal(1, rig.Shop.Measure.Sum("sinew.ordered.retries"));
        Assert.Equal(3.0, Assert.Single(rig.Shop.Measure.Recorded("sinew.ordered.wait")), precision: 3);
    }

    [Fact]
    public async Task Messages_sent_back_behind_a_failure_are_counted()
    {
        await using var rig = new Rig();
        var gate = Gate();
        rig.Inner.Script = async (name, _, _) =>
        {
            if (name == "a")
            {
                await gate.Task;
                throw new InvalidOperationException("boom");
            }

            return SettlementDecision.Complete;
        };
        var a = rig.Send(rig.Message("a", "k"));
        await rig.Inner.NextStartAsync();
        var b = rig.Send(rig.Message("b", "k"));
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => a);
        await Assert.ThrowsAsync<OrderedKeyInterruptedException>(() => b);

        Assert.Equal(1, rig.Shop.Measure.Sum("sinew.ordered.interrupted"));
    }

    /// <summary>Waits until the inner sink has logged the entry. The log is written by the test's own handler, so this waits for an event.</summary>
    private static async Task WaitForLog(Rig rig, string entry)
    {
        var guard = System.Diagnostics.Stopwatch.StartNew();
        while (!rig.Inner.Log.Contains(entry))
        {
            Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), "Did not see '" + entry + "' within 30 seconds.");
            await Task.Yield();
        }
    }
}
