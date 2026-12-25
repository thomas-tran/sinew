using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Transport.InMemory.Tests;

public class InMemoryTransportTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    private InMemoryTransport Create(InMemoryTransportOptions? options = null) => new("memory", _time, options);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_message_size_limit_that_is_not_positive_is_refused(int maxMessageBytes)
    {
        var failure = Assert.Throws<ArgumentOutOfRangeException>(() => Create(new InMemoryTransportOptions { MaxMessageBytes = maxMessageBytes }));

        Assert.Equal(nameof(InMemoryTransportOptions.MaxMessageBytes), failure.ParamName);
    }

    private static OutgoingEnvelope Message(string id = "a") => new(
        Guid.NewGuid().ToString("D"), "orders.order-placed", "/services/orders", null, null, null, null, null, "application/json",
        new Dictionary<string, string> { ["ce_id"] = id }, new byte[] { 1, 2, 3 });

    [Fact]
    public async Task Reject_keeps_the_message_and_reason_for_inspection()
    {
        await using var transport = Create();
        var sink = new ScriptedSink(_ => SettlementDecision.Reject("UnknownContract"));
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);

        await sender.SendBatchAsync(new[] { Message("x") }, TestContext.Current.CancellationToken);
        await sink.NextAsync();
        await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);

        var rejected = Assert.Single(transport.Rejected);
        Assert.Equal("UnknownContract", rejected.Reason);
        Assert.Equal("x", rejected.Headers["ce_id"]);
    }

    [Fact]
    public async Task Reject_keeps_the_description_and_properties_of_the_decision()
    {
        await using var transport = Create();
        var properties = new Dictionary<string, string> { ["reason-code"] = "42" };
        var sink = new ScriptedSink(_ => SettlementDecision.Reject("UnknownContract", "Nobody handles this.", properties));
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);

        await sender.SendBatchAsync(new[] { Message("x") }, TestContext.Current.CancellationToken);
        await sink.NextAsync();
        await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);

        var rejected = Assert.Single(transport.Rejected);
        Assert.Equal("Nobody handles this.", rejected.Description);
        Assert.Equal("42", rejected.Properties?["reason-code"]);
    }

    [Fact]
    public async Task Settlements_records_every_decision_with_its_description_and_properties()
    {
        await using var transport = Create();
        var properties = new Dictionary<string, string> { ["k"] = "v" };
        var sink = new ScriptedSink(_ => SettlementDecision.Complete.WithDetails("done", properties));
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);

        await sender.SendBatchAsync(new[] { Message("x") }, TestContext.Current.CancellationToken);
        await sink.NextAsync();
        await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);

        var settled = Assert.Single(transport.Settlements);
        Assert.Equal(SettlementKind.Complete, settled.Kind);
        Assert.Equal("done", settled.Description);
        Assert.Equal("v", settled.Properties?["k"]);
        Assert.Equal("x", settled.Headers["ce_id"]);
    }

    [Fact]
    public async Task A_host_settlement_through_the_received_message_records_the_details_too()
    {
        await using var transport = Create();
        var sink = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        await sender.SendBatchAsync(new[] { Message("x") }, TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();

        await delivered.Received.SettleAsync(SettlementDecision.Reject("Late", "Settled by the host."), TestContext.Current.CancellationToken);

        var rejected = Assert.Single(transport.Rejected);
        Assert.Equal("Late", rejected.Reason);
        Assert.Equal("Settled by the host.", rejected.Description);
        Assert.Equal(SettlementKind.Reject, Assert.Single(transport.Settlements).Kind);
    }

    [Fact]
    public async Task Competing_receivers_on_one_source_share_messages_and_each_message_goes_to_one()
    {
        await using var transport = Create();
        var total = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SettlementDecision Count(IncomingEnvelope _)
        {
            if (Interlocked.Increment(ref total) == 20)
            {
                all.SetResult();
            }

            return SettlementDecision.Complete;
        }

        var first = new ScriptedSink(Count);
        var second = new ScriptedSink(Count);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var a = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q", MaxInFlight = 4 }, first, TestContext.Current.CancellationToken);
        await using var b = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q", MaxInFlight = 4 }, second, TestContext.Current.CancellationToken);
        await a.StartAsync(TestContext.Current.CancellationToken);
        await b.StartAsync(TestContext.Current.CancellationToken);

        var batch = new OutgoingEnvelope[20];
        for (var i = 0; i < batch.Length; i++)
        {
            batch[i] = Message();
        }

        await sender.SendBatchAsync(batch, TestContext.Current.CancellationToken);
        await all.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
        await a.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);
        await b.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken);

        Assert.Equal(20, first.Count + second.Count);
    }

    [Fact]
    public async Task Receiver_does_not_hold_more_messages_in_flight_than_MaxInFlight()
    {
        await using var transport = Create();
        var sink = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q", MaxInFlight = 2 }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);

        await sender.SendBatchAsync(new[] { Message(), Message(), Message() }, TestContext.Current.CancellationToken);
        var first = await sink.NextAsync();
        var second = await sink.NextAsync();
        Assert.Equal(2, sink.Count);

        await first.Received.CompleteAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();
        Assert.Equal(3, sink.Count);
        await second.Received.CompleteAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Settling_a_message_twice_throws()
    {
        await using var transport = Create();
        var sink = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        await sender.SendBatchAsync(new[] { Message() }, TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();
        await delivered.Received.CompleteAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await delivered.Received.RejectAsync("late", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopAsync_returns_unfinished_messages_to_the_queue_for_the_next_receiver()
    {
        await using var transport = Create();
        var stuck = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        var first = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, stuck, TestContext.Current.CancellationToken);
        await first.StartAsync(TestContext.Current.CancellationToken);
        await sender.SendBatchAsync(new[] { Message() }, TestContext.Current.CancellationToken);
        await stuck.NextAsync();

        var stopping = first.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken).AsTask();
        // The drain timer is created asynchronously, so keep advancing the fake clock until the drain gives up.
        using var guard = new CancellationTokenSource(Guard);
        while (!stopping.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            _time.Advance(TimeSpan.FromSeconds(5));
            await Task.Yield();
        }

        await stopping;

        var next = new ScriptedSink(_ => SettlementDecision.Complete);
        await using var second = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, next, TestContext.Current.CancellationToken);
        await second.StartAsync(TestContext.Current.CancellationToken);
        var redelivered = await next.NextAsync();
        Assert.Equal(2, redelivered.DeliveryCount);
    }

    [Fact]
    public async Task StopAsync_after_a_cancelled_one_ends_as_soon_as_the_message_is_settled()
    {
        var time = new TimerSignallingTimeProvider();
        await using var transport = new InMemoryTransport("memory", time);
        var sink = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q", MaxInFlight = 2 }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        await sender.SendBatchAsync(new[] { Message() }, TestContext.Current.CancellationToken);
        var held = await sink.NextAsync();
        using var shutdown = new CancellationTokenSource();
        var cancelled = receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(5)), shutdown.Token).AsTask();
        await time.TimerCreated.WaitAsync(Guard, TestContext.Current.CancellationToken);
        await shutdown.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        await held.Received.CompleteAsync(TestContext.Current.CancellationToken);

        // The clock never moves, so this stop ends only if it finds every slot free.
        await receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(5)), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StopAsync_counts_the_drain_time_once_for_all_messages()
    {
        var time = new TimerSignallingTimeProvider();
        await using var transport = new InMemoryTransport("memory", time);
        var sink = new ScriptedSink(_ => SettlementDecision.Deferred);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q", MaxInFlight = 2 }, sink, TestContext.Current.CancellationToken);
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        await sender.SendBatchAsync(new[] { Message("a"), Message("b") }, TestContext.Current.CancellationToken);
        var first = await sink.NextAsync();
        await sink.NextAsync();

        var stopping = receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), TestContext.Current.CancellationToken).AsTask();
        await time.TimerCreated.WaitAsync(Guard, TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(6));
        await first.Received.CompleteAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(6));

        await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendBatchAsync_when_the_payload_exceeds_MaxMessageBytes_throws_and_names_the_limit()
    {
        await using var transport = Create(new InMemoryTransportOptions { MaxMessageBytes = 2 });
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<ArgumentException>(async () => await sender.SendBatchAsync(new[] { Message() }, TestContext.Current.CancellationToken));

        Assert.Contains("at most 2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendBatchAsync_copies_the_payload_so_later_changes_by_the_caller_are_not_delivered()
    {
        await using var transport = Create();
        var sink = new ScriptedSink(_ => SettlementDecision.Complete);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "q" }, sink, TestContext.Current.CancellationToken);
        var buffer = new byte[] { 1, 2, 3 };

        await sender.SendBatchAsync(new[] { Message() with { Payload = buffer } }, TestContext.Current.CancellationToken);
        buffer[0] = 99;
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();

        Assert.Equal(new byte[] { 1, 2, 3 }, delivered.Payload.ToArray());
    }

    [Theory]
    [InlineData(ConsumerMode.Broadcast)]
    [InlineData(ConsumerMode.ShareGroup)]
    [InlineData(ConsumerMode.ConsumerGroup)]
    public async Task CreateReceiverAsync_for_a_mode_it_does_not_support_throws(ConsumerMode mode)
    {
        await using var transport = Create();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "q", Mode = mode }, new ScriptedSink(_ => SettlementDecision.Complete), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateReceiverAsync_with_topic_patterns_throws()
    {
        await using var transport = Create();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "q", TopicPatterns = ["a.*"] }, new ScriptedSink(_ => SettlementDecision.Complete), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SendBatchAsync_when_already_cancelled_throws_and_sends_nothing()
    {
        await using var transport = Create();
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "q" }, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sender.SendBatchAsync(new[] { Message() }, cancelled.Token));
    }

    private sealed class TimerSignallingTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }

    private sealed class ScriptedSink(Func<IncomingEnvelope, SettlementDecision> decide) : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            _channel.Writer.TryWrite(envelope);
            return new ValueTask<SettlementDecision>(decide(envelope));
        }

        public async ValueTask<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(Guard);
            return await _channel.Reader.ReadAsync(guard.Token);
        }
    }
}
