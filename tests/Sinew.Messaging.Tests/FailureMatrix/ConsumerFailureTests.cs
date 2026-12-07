using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>
/// Consumer rows of the failure matrix (docs/guide/operations/failure-behaviour.md): a store that fails under the consumer, a
/// delivery that overlaps its own redelivery, and a process that dies between commit and settlement. The guarantee under test is the
/// one the docs state: the handler's effects commit at most once per message, and every failure ends in a redelivery, never a loss.
/// </summary>
public class ConsumerFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static IncomingEnvelope Envelope(SerializedMessage message, int deliveryCount = 1) => new()
    {
        Headers = CloudEventsHeaders.Write(message.Header),
        Payload = message.Payload,
        DeliveryCount = deliveryCount,
        Received = new StubReceived(),
    };

    private static MessageConsumer Consumer(ShopHarness shop, IMessageStore store, Action<MessageConsumerOptions>? configure = null)
    {
        var options = new MessageConsumerOptions { Name = "inventory" };
        configure?.Invoke(options);
        return new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, options, shop.Meters);
    }

    private static async Task<int> StagedRowCountAsync(ShopHarness shop) =>
        (await shop.InnerStore.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct)).Count;

    // A handler that records what it did and stages one follow-up, so "the effect committed" is observable as one outbox row.
    private sealed class Effects
    {
        private int _entered;

        public int Entered => Volatile.Read(ref _entered);

        public async ValueTask HandleAsync(OrderPlaced message, ConsumeContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _entered);
            await context.StageAsync(new ReserveStock(message.OrderId, message.Sku, message.Quantity), null, ct);
        }
    }

    [Fact]
    public async Task Store_outage_while_recording_the_inbox_entry_retries_the_message_and_the_redelivery_commits_it_once()
    {
        await using var shop = new ShopHarness();
        var store = new FaultInjectingStore(shop.InnerStore);
        var effects = new Effects();
        var consumer = Consumer(shop, store).Handle<OrderPlaced>(effects.HandleAsync);
        var envelope = Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1)));
        store.FailNext(StoreOperation.RecordInbox);

        var first = await consumer.OnMessageAsync(envelope, Ct);
        var second = await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, effects.Entered);
        Assert.Equal(1, await StagedRowCountAsync(shop));
        Assert.Equal(1, shop.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "retry"));
        Assert.Equal(0, shop.Measure.Sum("sinew.duplicates"));
    }

    [Fact]
    public async Task Store_outage_at_commit_rolls_back_the_handlers_work_and_the_redelivery_commits_it_once()
    {
        await using var shop = new ShopHarness();
        var store = new FaultInjectingStore(shop.InnerStore);
        var effects = new Effects();
        var consumer = Consumer(shop, store).Handle<OrderPlaced>(effects.HandleAsync);
        var envelope = Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1)));
        store.FailNext(StoreOperation.Commit);

        var first = await consumer.OnMessageAsync(envelope, Ct);
        var rowsAfterFailure = await StagedRowCountAsync(shop);
        var second = await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal(0, rowsAfterFailure);
        Assert.Equal(SettlementKind.Complete, second.Kind);

        // The handler ran twice because its first run was rolled back with the inbox record: the effect still exists once.
        Assert.Equal(2, effects.Entered);
        Assert.Equal(1, await StagedRowCountAsync(shop));
        Assert.Equal(0, shop.Measure.Sum("sinew.duplicates"));
    }

    [Fact]
    public async Task Store_outage_while_the_handler_stages_a_follow_up_retries_the_message_and_stages_nothing_from_the_failed_attempt()
    {
        await using var shop = new ShopHarness();
        var store = new FaultInjectingStore(shop.InnerStore);
        var effects = new Effects();
        var consumer = Consumer(shop, store).Handle<OrderPlaced>(effects.HandleAsync);
        var envelope = Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1)));
        store.FailNext(StoreOperation.Stage);

        var first = await consumer.OnMessageAsync(envelope, Ct);
        var rowsAfterFailure = await StagedRowCountAsync(shop);
        var second = await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal(0, rowsAfterFailure);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, await StagedRowCountAsync(shop));
    }

    [Fact]
    public async Task Store_outage_that_outlasts_every_attempt_rejects_the_message_as_retries_exhausted_and_commits_nothing()
    {
        await using var shop = new ShopHarness();
        var store = new FaultInjectingStore(shop.InnerStore);
        var effects = new Effects();
        var consumer = Consumer(shop, store, o => o.MaxDeliveryAttempts = 3).Handle<OrderPlaced>(effects.HandleAsync);
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        store.FailNext(StoreOperation.BeginTransaction, times: 10);

        var decisions = new List<SettlementDecision>();
        for (var delivery = 1; delivery <= 3; delivery++)
        {
            decisions.Add(await consumer.OnMessageAsync(Envelope(message, delivery), Ct));
        }

        Assert.Equal([SettlementKind.RetryLater, SettlementKind.RetryLater, SettlementKind.Reject], decisions.Select(d => d.Kind));
        Assert.Equal(RejectReason.RetriesExhausted, decisions[^1].Reason);
        Assert.Equal(0, effects.Entered);
        Assert.Equal(0, await StagedRowCountAsync(shop));
    }

    [Fact]
    public async Task A_redelivery_that_overlaps_the_running_handler_waits_for_it_and_completes_as_a_duplicate()
    {
        // Lease loss during the handler: the broker gave the message to a second receiver while the first still works on it.
        await using var shop = new ShopHarness();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var consumer = Consumer(shop, shop.InnerStore).Handle<OrderPlaced>(async (m, context, ct) =>
        {
            Interlocked.Increment(ref entered);
            await context.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct);
            running.TrySetResult();
            await release.Task;
        });
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

        var first = consumer.OnMessageAsync(Envelope(message), Ct).AsTask();
        await running.Task;
        var second = consumer.OnMessageAsync(Envelope(message, deliveryCount: 2), Ct).AsTask();
        release.SetResult();
        var decisions = await Task.WhenAll(first, second);

        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(1, Volatile.Read(ref entered));
        Assert.Equal(1, await StagedRowCountAsync(shop));
        Assert.Equal(1, shop.Measure.Sum("sinew.duplicates", "sinew.layer", "consumer"));
    }

    [Fact]
    public async Task A_redelivery_that_overlaps_a_handler_which_then_fails_runs_the_handler_itself_and_commits_once()
    {
        await using var shop = new ShopHarness();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var consumer = Consumer(shop, shop.InnerStore).Handle<OrderPlaced>(async (m, context, ct) =>
        {
            var attempt = Interlocked.Increment(ref entered);
            await context.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct);
            if (attempt == 1)
            {
                running.TrySetResult();
                await release.Task;
                throw new InvalidOperationException("the first attempt fails after the lease was lost");
            }
        });
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

        var first = consumer.OnMessageAsync(Envelope(message), Ct).AsTask();
        await running.Task;
        var second = consumer.OnMessageAsync(Envelope(message, deliveryCount: 2), Ct).AsTask();
        release.SetResult();
        var decisions = await Task.WhenAll(first, second);

        Assert.Equal(SettlementKind.RetryLater, decisions[0].Kind);
        Assert.Equal(SettlementKind.Complete, decisions[1].Kind);
        Assert.Equal(2, Volatile.Read(ref entered));
        Assert.Equal(1, await StagedRowCountAsync(shop));
    }

    [Fact]
    public async Task A_redelivery_while_the_succeeded_hook_runs_runs_the_hook_again_as_a_duplicate()
    {
        // Lease loss during a hook: the hook is at least once, so the second receiver runs it too, flagged as a duplicate.
        await using var shop = new ShopHarness();
        var inHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookRuns = new List<bool>();
        var handlerRuns = 0;
        var consumer = Consumer(shop, shop.InnerStore, o => o.OnSucceeded = async (context, _) =>
        {
            lock (hookRuns)
            {
                hookRuns.Add(context.IsDuplicate);
            }

            inHook.TrySetResult();
            await release.Task;
        }).Handle<OrderPlaced>((_, _, _) =>
        {
            Interlocked.Increment(ref handlerRuns);
            return default;
        });
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

        var first = consumer.OnMessageAsync(Envelope(message), Ct).AsTask();
        await inHook.Task;
        var second = consumer.OnMessageAsync(Envelope(message, deliveryCount: 2), Ct).AsTask();
        release.SetResult();
        var decisions = await Task.WhenAll(first, second);

        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(1, Volatile.Read(ref handlerRuns));
        Assert.Equal([false, true], hookRuns.OrderBy(duplicate => duplicate));
    }

    [Fact]
    public async Task Crash_between_the_handler_commit_and_settlement_redelivers_and_the_inbox_runs_the_handler_once()
    {
        await using var shop = new ShopHarness();
        var effects = new Effects();
        var consumer = Consumer(shop, shop.InnerStore).Handle<OrderPlaced>(effects.HandleAsync);
        var sink = new CrashAfterCommitSink(consumer, crashes: 1);
        await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        await using var receiver = await shop.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = "orders", MaxInFlight = 1 }, sink, Ct);
        await receiver.StartAsync(Ct);
        using var relay = shop.CreateRelay();

        await relay.RunOnceAsync(Ct);
        var deliveries = await sink.WaitForCompletedDeliveriesAsync(2);

        // The process died after commit and before the broker heard about it. The broker redelivered; the inbox found the record.
        Assert.Equal([1, 2], deliveries.Select(d => d.DeliveryCount));
        Assert.Equal(1, effects.Entered);
        Assert.Equal(1, await StagedRowCountAsync(shop));
        Assert.Equal(SettlementKind.Complete, deliveries[1].Decision.Kind);
        Assert.Equal(1, shop.Measure.Sum("sinew.duplicates", "sinew.layer", "consumer"));
    }

    // Stands for a consumer process that is killed after the handler's transaction committed: the work is durable, the broker is not told.
    private sealed class CrashAfterCommitSink(MessageConsumer inner, int crashes) : IMessageSink
    {
        private readonly List<(int DeliveryCount, SettlementDecision Decision)> _completed = [];
        private readonly Channel<bool> _signal = Channel.CreateUnbounded<bool>();
        private int _remaining = crashes;

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            lock (_completed)
            {
                _completed.Add((envelope.DeliveryCount, decision));
            }

            _signal.Writer.TryWrite(true);
            if (Interlocked.Decrement(ref _remaining) >= 0)
            {
                throw new InvalidOperationException("the process died before it could settle the message");
            }

            return decision;
        }

        public async Task<IReadOnlyList<(int DeliveryCount, SettlementDecision Decision)>> WaitForCompletedDeliveriesAsync(int count)
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < count; i++)
            {
                await _signal.Reader.ReadAsync(guard.Token);
            }

            lock (_completed)
            {
                return [.. _completed];
            }
        }
    }
}
