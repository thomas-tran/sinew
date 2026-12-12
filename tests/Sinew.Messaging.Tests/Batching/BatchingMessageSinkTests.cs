using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Batching;

/// <summary>The sink turns the transport's one-message calls into batches: closed by size or by time, per tenant, and held under lease renewal.</summary>
public class BatchingMessageSinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ShopHarness _shop = new();

        public Rig(Action<BatchOptions>? configure = null, Func<MessageBatch<OrderPlaced>, CancellationToken, ValueTask>? handler = null)
        {
            var options = new BatchOptions { MaxSize = 3, MaxWait = TimeSpan.FromSeconds(2) };
            configure?.Invoke(options);
            Options = options;
            Consumer = new MessageConsumer(_shop.Store, _shop.Serializer, _shop.Stager, _shop.Time, new MessageConsumerOptions { Name = "inventory" }, _shop.Meters)
                .HandleBatch<OrderPlaced>(async (batch, ct) =>
                {
                    Batches.Add(batch.Select(i => i.Message.Sku).ToArray());
                    if (handler is not null)
                    {
                        await handler(batch, ct);
                    }
                });
            Sink = new BatchingMessageSink(Consumer, CloudEventsWireProfile.Instance, options, _shop.Time, "inventory", _shop.Meters);
        }

        public BatchOptions Options { get; }

        public MessageConsumer Consumer { get; }

        public BatchingMessageSink Sink { get; }

        public List<string[]> Batches { get; } = [];

        public ShopHarness Shop => _shop;

        public SpyReceived Received { get; } = new();

        public IncomingEnvelope Message(string sku, string? tenant = null, IReceivedMessage? received = null, int deliveryCount = 1)
        {
            var message = _shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), sku, 1), tenant is null ? null : new StageOptions { Tenant = tenant });
            return new IncomingEnvelope
            {
                Headers = CloudEventsHeaders.Write(message.Header),
                Payload = message.Payload,
                DeliveryCount = deliveryCount,
                Received = received ?? Received,
            };
        }

        public ValueTask DisposeAsync() => _shop.DisposeAsync();
    }

    [Fact]
    public async Task A_batch_closes_when_it_reaches_the_size_limit_and_each_caller_gets_its_own_decision()
    {
        await using var rig = new Rig();

        var calls = new[] { "a", "b", "c" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();
        var decisions = await Task.WhenAll(calls);

        Assert.Equal([["a", "b", "c"]], rig.Batches);
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(3, Assert.Single(rig.Shop.Measure.RecordedCounts("sinew.batch.size")));
    }

    [Fact]
    public async Task A_batch_closes_when_the_wait_runs_out_even_if_it_is_not_full()
    {
        await using var rig = new Rig();
        var first = rig.Sink.OnMessageAsync(rig.Message("a"), Ct).AsTask();
        var second = rig.Sink.OnMessageAsync(rig.Message("b"), Ct).AsTask();

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(first.IsCompleted);
        Assert.Empty(rig.Batches);

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(1));
        var decisions = await Task.WhenAll(first, second);

        Assert.Equal([["a", "b"]], rig.Batches);
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
    }

    [Fact]
    public async Task The_wait_counts_from_the_first_message_of_the_batch_not_the_last()
    {
        await using var rig = new Rig();
        var first = rig.Sink.OnMessageAsync(rig.Message("a"), Ct).AsTask();
        rig.Shop.Time.Advance(TimeSpan.FromMilliseconds(1500));
        var second = rig.Sink.OnMessageAsync(rig.Message("b"), Ct).AsTask();

        rig.Shop.Time.Advance(TimeSpan.FromMilliseconds(500));
        await Task.WhenAll(first, second);

        Assert.Equal([["a", "b"]], rig.Batches);
        Assert.Equal(2.0, Assert.Single(rig.Shop.Measure.Recorded("sinew.batch.wait")), precision: 3);
    }

    [Fact]
    public async Task A_batch_that_closed_by_size_does_not_fire_a_stale_timer_for_the_next_one()
    {
        await using var rig = new Rig(o => o.MaxSize = 2);
        await Task.WhenAll(rig.Sink.OnMessageAsync(rig.Message("a"), Ct).AsTask(), rig.Sink.OnMessageAsync(rig.Message("b"), Ct).AsTask());
        var next = rig.Sink.OnMessageAsync(rig.Message("c"), Ct).AsTask();

        rig.Shop.Time.Advance(TimeSpan.FromMilliseconds(1999));

        // The first batch's two-second timer is long gone; "c" has its own full wait.
        Assert.False(next.IsCompleted);
        rig.Shop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await next;
        Assert.Equal([["a", "b"], ["c"]], rig.Batches);
    }

    [Fact]
    public async Task Messages_of_different_tenants_never_share_a_batch()
    {
        await using var rig = new Rig(o => o.MaxSize = 2);
        var t1a = rig.Sink.OnMessageAsync(rig.Message("t1-a", "tenant-1"), Ct).AsTask();
        var t2a = rig.Sink.OnMessageAsync(rig.Message("t2-a", "tenant-2"), Ct).AsTask();
        var t1b = rig.Sink.OnMessageAsync(rig.Message("t1-b", "tenant-1"), Ct).AsTask();

        await Task.WhenAll(t1a, t1b);
        Assert.False(t2a.IsCompleted);
        Assert.Equal([["t1-a", "t1-b"]], rig.Batches);

        rig.Shop.Time.Advance(TimeSpan.FromSeconds(2));
        await t2a;
        Assert.Equal([["t1-a", "t1-b"], ["t2-a"]], rig.Batches);
    }

    [Fact]
    public async Task A_failing_message_is_isolated_and_the_others_of_the_batch_complete()
    {
        await using var rig = new Rig(handler: (batch, _) =>
            batch.Any(i => i.Message.Sku == "poison") ? throw new InvalidOperationException("poison") : default);

        var calls = new[] { "a", "poison", "c" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();
        var decisions = await Task.WhenAll(calls);

        Assert.Equal([SettlementKind.Complete, SettlementKind.RetryLater, SettlementKind.Complete], decisions.Select(d => d.Kind));
    }

    /// <summary>Signals every renewal, so a test waits for the event instead of for time to pass.</summary>
    private sealed class SignalingReceived : IReceivedMessage
    {
        private readonly System.Threading.Channels.Channel<bool> _renewed = System.Threading.Channels.Channel.CreateUnbounded<bool>();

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
    public async Task Message_leases_are_renewed_while_the_batch_fills_and_while_the_handler_runs()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(
            o =>
            {
                o.MaxWait = TimeSpan.FromMinutes(1);
                o.LeaseRenewInterval = TimeSpan.FromSeconds(10);
            },
            async (_, _) =>
            {
                running.SetResult();
                await release.Task;
            });
        var held = new SignalingReceived();
        var first = rig.Sink.OnMessageAsync(rig.Message("a", received: held), Ct).AsTask();

        // Filling: the batch stays open for a minute, a broker lock may be shorter, so the lease is renewed on the interval.
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(10));
        await held.NextRenewalAsync();
        var rest = new[] { "b", "c" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The handler is blocked from here on, and the message is still held.
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(10));
        await held.NextRenewalAsync();

        release.SetResult();
        await Task.WhenAll(rest.Append(first));
    }

    [Fact]
    public async Task A_message_whose_token_is_cancelled_while_waiting_leaves_the_batch_and_is_not_handled()
    {
        await using var rig = new Rig();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var leaving = rig.Sink.OnMessageAsync(rig.Message("gone"), cts.Token).AsTask();
        var staying = rig.Sink.OnMessageAsync(rig.Message("stays"), Ct).AsTask();

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        rig.Shop.Time.Advance(TimeSpan.FromSeconds(2));
        await staying;

        Assert.Equal([["stays"]], rig.Batches);
    }

    [Fact]
    public async Task One_member_whose_token_is_cancelled_while_the_batch_runs_does_not_cancel_the_handler_for_the_others()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerWasCancelled = false;
        await using var rig = new Rig(o => o.MaxSize = 2, async (_, ct) =>
        {
            running.SetResult();
            await release.Task;
            handlerWasCancelled = ct.IsCancellationRequested;
        });
        using var firstLeaves = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var first = rig.Sink.OnMessageAsync(rig.Message("a"), firstLeaves.Token).AsTask();
        var second = rig.Sink.OnMessageAsync(rig.Message("b"), Ct).AsTask();
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await firstLeaves.CancelAsync();
        release.SetResult();
        var decision = await second;

        Assert.False(handlerWasCancelled);
        Assert.Equal(SettlementKind.Complete, decision.Kind);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task A_batch_whose_every_member_token_is_cancelled_cancels_the_handler()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(o => o.MaxSize = 2, async (_, ct) =>
        {
            running.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = new[] { "a", "b" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), stopping.Token).AsTask()).ToArray();
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await stopping.CancelAsync();

        foreach (var call in calls)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
    }

    [Fact]
    public async Task A_second_batch_waits_for_the_first_when_only_one_may_run()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(o => o.MaxSize = 2, async (batch, _) =>
        {
            if (batch.Any(i => i.Message.Sku == "a"))
            {
                firstRunning.SetResult();
                await release.Task;
            }
        });
        var first = new[] { "a", "b" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();
        await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var second = new[] { "c", "d" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();
        await SpinAsync(() => rig.Sink.BatchesWaiting > 0);

        // The second batch is closed and parked on the slot; its handler has not been called.
        Assert.Single(rig.Batches);

        release.SetResult();
        await Task.WhenAll(first.Concat(second));
        Assert.Equal([["a", "b"], ["c", "d"]], rig.Batches);
    }

    [Fact]
    public async Task Two_batches_run_together_when_two_are_allowed()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var bothRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(o =>
        {
            o.MaxSize = 1;
            o.MaxConcurrentBatches = 2;
        }, async (_, _) =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothRunning.SetResult();
            }

            await release.Task;
        });
        var calls = new[] { "a", "b" }.Select(sku => rig.Sink.OnMessageAsync(rig.Message(sku), Ct).AsTask()).ToArray();

        await bothRunning.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        release.SetResult();
        await Task.WhenAll(calls);

        Assert.Equal(2, rig.Batches.Count);
    }

    [Fact]
    public async Task A_message_the_profile_cannot_read_is_still_handed_to_the_consumer_to_be_rejected()
    {
        await using var rig = new Rig(o => o.MaxSize = 1);
        var garbage = new IncomingEnvelope { Headers = new Dictionary<string, string>(), Payload = new byte[] { 1 }, Received = new SpyReceived() };

        var decision = await rig.Sink.OnMessageAsync(garbage, Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(1, 1, 1, 0)]
    public async Task Options_out_of_range_are_refused(int size, int waitMs, int concurrent, int renewMs)
    {
        var options = new BatchOptions
        {
            MaxSize = size,
            MaxWait = TimeSpan.FromMilliseconds(waitMs),
            MaxConcurrentBatches = concurrent,
            LeaseRenewInterval = TimeSpan.FromMilliseconds(renewMs),
        };
        await using var shop = new ShopHarness();
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory" }, shop.Meters);

        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchingMessageSink(consumer, CloudEventsWireProfile.Instance, options, shop.Time, "inventory"));
    }

    /// <summary>Yields until the condition holds. The guard only turns a hang into a failure; it never decides the outcome.</summary>
    private static async Task SpinAsync(Func<bool> condition)
    {
        var guard = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), "The condition did not hold within 30 seconds.");
            await Task.Yield();
        }
    }
}
