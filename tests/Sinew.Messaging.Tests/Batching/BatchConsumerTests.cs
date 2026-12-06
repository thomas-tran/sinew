using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Batching;

/// <summary>
/// A batch is one store transaction: the inbox records, the handler's writes and the messages it stages commit together or not at all.
/// Settlement stays per message, so a failure is isolated to the message that caused it.
/// </summary>
public class BatchConsumerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SerializedMessage Placed(ShopHarness shop, string sku = "SKU-1") =>
        shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), sku, 1));

    private static IncomingEnvelope[] Envelopes(IEnumerable<SerializedMessage> messages, int deliveryCount = 1) =>
        messages.Select(m => Envelope(m, deliveryCount)).ToArray();

    private static async Task<IReadOnlyList<ClaimedOutboxMessage>> StagedRows(ShopHarness shop) =>
        await shop.InnerStore.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 1000, TimeSpan.FromMinutes(1)), Ct);

    /// <summary>A handler that stages one follow-up per message, which is the "effect" a test can count: it exists only if the batch transaction committed.</summary>
    private static async ValueTask StageFollowUps(MessageBatch<OrderPlaced> batch, CancellationToken ct)
    {
        foreach (var item in batch)
        {
            await item.Context.StageAsync(new ReserveStock(item.Message.OrderId, item.Message.Sku, item.Message.Quantity), null, ct);
        }
    }

    private static MessageConsumer BatchConsumer(
        ShopHarness shop, Func<MessageBatch<OrderPlaced>, CancellationToken, ValueTask>? handler = null, Action<MessageConsumerOptions>? configure = null, ILogger<MessageConsumer>? logger = null) =>
        Consumer(shop, configure, logger).HandleBatch(handler ?? StageFollowUps);

    private static bool HasSku(MessageBatch<OrderPlaced> batch, string sku) => batch.Any(i => i.Message.Sku == sku);

    [Fact]
    public async Task A_batch_runs_the_handler_once_with_every_message_in_arrival_order_and_completes_each()
    {
        await using var shop = new ShopHarness();
        var seen = new List<string[]>();
        var messages = Enumerable.Range(0, 4).Select(i => Placed(shop, "SKU-" + i)).ToArray();
        var consumer = BatchConsumer(shop, (batch, _) =>
        {
            seen.Add(batch.Select(i => i.Message.Sku).ToArray());
            return default;
        });

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal([["SKU-0", "SKU-1", "SKU-2", "SKU-3"]], seen);
        Assert.Equal(4, decisions.Count);
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
    }

    [Fact]
    public async Task Staged_messages_and_inbox_records_commit_together_so_a_replay_is_all_duplicates()
    {
        await using var shop = new ShopHarness();
        var messages = Enumerable.Range(0, 3).Select(_ => Placed(shop)).ToArray();
        var handlerRuns = 0;
        var consumer = BatchConsumer(shop, async (batch, ct) =>
        {
            handlerRuns++;
            await StageFollowUps(batch, ct);
        });

        await consumer.OnBatchAsync(Envelopes(messages), Ct);
        var replay = await consumer.OnBatchAsync(Envelopes(messages, 2), Ct);

        Assert.Equal(3, (await StagedRows(shop)).Count);
        Assert.Equal(1, handlerRuns);
        Assert.All(replay, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(3, shop.Measure.Sum("sinew.duplicates", "sinew.layer", "consumer"));
    }

    [Fact]
    public async Task A_handler_failure_rolls_the_whole_batch_back_and_isolates_the_failing_message()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok-1"), Placed(shop, "poison"), Placed(shop, "ok-2") };
        var batchSizes = new List<int>();
        var consumer = BatchConsumer(shop, async (batch, ct) =>
        {
            batchSizes.Add(batch.Count);

            // Written before the throw: it must not survive the rollback.
            await StageFollowUps(batch, ct);
            if (HasSku(batch, "poison"))
            {
                throw new InvalidOperationException("poison");
            }
        });

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal([SettlementKind.Complete, SettlementKind.RetryLater, SettlementKind.Complete], decisions.Select(d => d.Kind));
        Assert.Equal([3, 1, 1, 1], batchSizes);
        Assert.Equal(2, (await StagedRows(shop)).Count);
        Assert.Equal(1, shop.Measure.Sum("sinew.batch.isolations"));
    }

    [Fact]
    public async Task Without_isolation_a_failing_handler_fails_every_message_of_the_batch_and_commits_nothing()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop), Placed(shop), Placed(shop) };
        var consumer = BatchConsumer(
            shop,
            async (batch, ct) =>
            {
                await StageFollowUps(batch, ct);
                throw new InvalidOperationException("boom");
            },
            o => o.IsolateBatchFailures = false);

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.All(decisions, d => Assert.Equal(SettlementKind.RetryLater, d.Kind));
        Assert.Empty(await StagedRows(shop));

        // The rollback also removed the inbox records: a second attempt runs the handler again instead of skipping as a duplicate.
        var runs = 0;
        var again = BatchConsumer(shop, (_, _) =>
        {
            runs++;
            return default;
        });
        await again.OnBatchAsync(Envelopes(messages, 2), Ct);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_commit_failure_rolls_the_batch_back_and_the_messages_are_then_committed_one_by_one()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop), Placed(shop) };
        var consumer = BatchConsumer(shop);
        shop.Store.FailNextCommit = true;

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(2, (await StagedRows(shop)).Count);
    }

    [Fact]
    public async Task A_poison_message_on_its_last_attempt_is_rejected_and_its_neighbours_complete()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok"), Placed(shop, "poison") };
        var consumer = BatchConsumer(
            shop,
            (batch, _) => HasSku(batch, "poison") ? throw new InvalidOperationException("poison") : default,
            o => o.MaxDeliveryAttempts = 3);

        var decisions = await consumer.OnBatchAsync(Envelopes(messages, 3), Ct);

        Assert.Equal(SettlementKind.Complete, decisions[0].Kind);
        Assert.Equal(SettlementKind.Reject, decisions[1].Kind);
        Assert.Equal(RejectReason.RetriesExhausted, decisions[1].Reason);
    }

    [Fact]
    public async Task A_RejectMessageException_isolated_to_one_message_rejects_only_that_message_with_its_reason()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok"), Placed(shop, "bad") };
        var consumer = BatchConsumer(shop, (batch, _) =>
            HasSku(batch, "bad") ? throw new RejectMessageException("OutOfStock", "No stock.") : default);

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal(SettlementKind.Complete, decisions[0].Kind);
        Assert.Equal(SettlementKind.Reject, decisions[1].Kind);
        Assert.Equal("OutOfStock", decisions[1].Reason);
    }

    [Fact]
    public async Task A_RejectMessageException_in_a_batch_that_is_not_isolated_is_an_ordinary_failure()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop), Placed(shop) };
        var consumer = BatchConsumer(
            shop,
            (_, _) => throw new RejectMessageException("OutOfStock", "No stock."),
            o => o.IsolateBatchFailures = false);

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        // With two messages in the exception's scope the reject cannot name its message, so neither is refused for good.
        Assert.All(decisions, d => Assert.Equal(SettlementKind.RetryLater, d.Kind));
    }

    [Fact]
    public async Task Messages_already_handled_complete_without_reaching_the_handler()
    {
        await using var shop = new ShopHarness();
        var first = Placed(shop);
        var second = Placed(shop);
        await BatchConsumer(shop).OnBatchAsync(Envelopes([first]), Ct);
        var seen = new List<int>();
        var again = BatchConsumer(shop, (batch, _) =>
        {
            seen.Add(batch.Count);
            return default;
        });

        var decisions = await again.OnBatchAsync(Envelopes([first, second], 2), Ct);

        Assert.Equal([1], seen);
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
    }

    [Fact]
    public async Task A_batch_of_only_duplicates_does_not_run_the_handler()
    {
        await using var shop = new ShopHarness();
        var message = Placed(shop);
        var runs = 0;
        var consumer = BatchConsumer(shop, (_, _) =>
        {
            runs++;
            return default;
        });
        await consumer.OnBatchAsync(Envelopes([message]), Ct);

        var decisions = await consumer.OnBatchAsync(Envelopes([message], 2), Ct);

        Assert.Equal(1, runs);
        Assert.Equal(SettlementKind.Complete, Assert.Single(decisions).Kind);
    }

    [Fact]
    public async Task A_message_id_reused_with_another_payload_is_rejected_alone()
    {
        await using var shop = new ShopHarness();
        var original = Placed(shop);
        var consumer = BatchConsumer(shop);
        await consumer.OnBatchAsync(Envelopes([original]), Ct);
        var forged = Envelope(original, 2);
        var other = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "other", 9));
        var forgedEnvelope = new IncomingEnvelope { Headers = forged.Headers, Payload = other.Payload, DeliveryCount = 2, Received = forged.Received };
        var fresh = Envelope(Placed(shop));

        var decisions = await consumer.OnBatchAsync([forgedEnvelope, fresh], Ct);

        Assert.Equal(SettlementKind.Reject, decisions[0].Kind);
        Assert.Equal(RejectReason.IdConflict, decisions[0].Reason);
        Assert.Equal(SettlementKind.Complete, decisions[1].Kind);
    }

    [Fact]
    public async Task A_message_of_a_contract_with_no_batch_handler_is_rejected_and_the_others_still_run()
    {
        await using var shop = new ShopHarness();
        var stray = shop.Serializer.Serialize(new ReserveStock(Guid.NewGuid(), "x", 1));
        var messages = new[] { Placed(shop), stray, Placed(shop) };
        var seen = new List<int>();
        var consumer = BatchConsumer(shop, (batch, _) =>
        {
            seen.Add(batch.Count);
            return default;
        });

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal([SettlementKind.Complete, SettlementKind.Reject, SettlementKind.Complete], decisions.Select(d => d.Kind));
        Assert.Equal(RejectReason.NoHandler, decisions[1].Reason);
        Assert.Equal([2], seen);
    }

    [Fact]
    public async Task OnSucceeded_runs_for_each_message_after_the_commit_and_a_failing_hook_retries_only_that_message()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "a"), Placed(shop, "b"), Placed(shop, "c") };
        var hooked = new List<string>();
        var badId = messages[1].Header.Id;
        var consumer = BatchConsumer(shop, configure: o => o.OnSucceeded = (context, _) =>
        {
            hooked.Add(context.Header.Id);
            return context.Header.Id == badId ? throw new InvalidOperationException("downstream down") : default;
        });

        var decisions = await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal(messages.Select(m => m.Header.Id), hooked);
        Assert.Equal([SettlementKind.Complete, SettlementKind.RetryLater, SettlementKind.Complete], decisions.Select(d => d.Kind));

        // The batch committed: the failed hook does not undo the effects of its neighbours or its own.
        Assert.Equal(3, (await StagedRows(shop)).Count);
    }

    [Fact]
    public async Task OnFailed_runs_for_each_failed_message_with_its_own_decision()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok"), Placed(shop, "poison") };
        var failed = new List<(string Id, SettlementKind Kind)>();
        var consumer = BatchConsumer(
            shop,
            (batch, _) => HasSku(batch, "poison") ? throw new InvalidOperationException("poison") : default,
            o => o.OnFailed = (context, _) =>
            {
                failed.Add((context.Header!.Id, context.Decision.Kind));
                return default;
            });

        await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal([(messages[1].Header.Id, SettlementKind.RetryLater)], failed);
    }

    [Fact]
    public async Task A_rejected_message_of_a_batch_is_quarantined()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok"), Placed(shop, "bad") };
        var consumer = BatchConsumer(
            shop,
            (batch, _) => HasSku(batch, "bad") ? throw new RejectMessageException("Bad", "bad") : default,
            o => o.QuarantineRejected = true);

        await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal(1, shop.Measure.Sum("sinew.quarantine.added"));
    }

    [Fact]
    public async Task A_store_less_batch_consumer_runs_the_handler_without_a_transaction()
    {
        await using var shop = new ShopHarness();
        bool? hasTransaction = null;
        var consumer = new MessageConsumer(null, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory", UseMessageStore = false }, shop.Meters)
            .HandleBatch<OrderPlaced>((batch, _) =>
            {
                hasTransaction = batch.HasTransaction;
                return default;
            });

        var decisions = await consumer.OnBatchAsync(Envelopes([Placed(shop), Placed(shop)]), Ct);

        Assert.False(hasTransaction);
        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
    }

    [Fact]
    public async Task Cancellation_while_the_handler_runs_reaches_the_caller_and_commits_nothing()
    {
        await using var shop = new ShopHarness();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var consumer = BatchConsumer(shop, async (batch, ct) =>
        {
            await StageFollowUps(batch, ct);
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await consumer.OnBatchAsync(Envelopes([Placed(shop), Placed(shop)]), cts.Token));

        Assert.Empty(await StagedRows(shop));
    }

    [Fact]
    public async Task Inbox_records_are_written_in_message_id_order_whatever_the_arrival_order()
    {
        await using var shop = new ShopHarness();
        var recorded = new List<string>();
        var messages = Enumerable.Range(0, 6).Select(_ => Placed(shop)).ToArray();
        var consumer = BatchConsumer(shop, configure: o => o.Dedupe = new RecordingDedupe(recorded));

        await consumer.OnBatchAsync(Envelopes(messages), Ct);

        // Two batches that hold the same ids and take their inbox locks in different orders would wait on each other for ever.
        Assert.Equal(messages.Select(m => m.Header.Id).Order(StringComparer.Ordinal), recorded);
    }

    private sealed class RecordingDedupe(List<string> recorded) : IDedupeStrategy
    {
        public ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct)
        {
            recorded.Add(header.Id);
            return new(DedupeDecision.Proceed);
        }
    }

    [Fact]
    public async Task A_single_message_for_a_contract_with_only_a_batch_handler_runs_as_a_batch_of_one()
    {
        await using var shop = new ShopHarness();
        var seen = new List<int>();
        var consumer = BatchConsumer(shop, (batch, _) =>
        {
            seen.Add(batch.Count);
            return default;
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal([1], seen);
    }

    [Fact]
    public async Task Each_item_carries_its_own_envelope_delivery_count_and_idempotency_key()
    {
        await using var shop = new ShopHarness();
        var message = Placed(shop);
        string? id = null;
        var deliveries = 0;
        string? key = null;
        var consumer = BatchConsumer(shop, (batch, _) =>
        {
            id = batch[0].Context.Header.Id;
            deliveries = batch[0].Context.DeliveryCount;
            key = batch[0].Context.IdempotencyKey;
            return default;
        });

        await consumer.OnBatchAsync(Envelopes([message], 2), Ct);

        Assert.Equal(message.Header.Id, id);
        Assert.Equal(2, deliveries);
        Assert.Equal("inventory:" + message.Header.Id, key);
    }

    [Fact]
    public async Task Outcomes_are_counted_per_message()
    {
        await using var shop = new ShopHarness();
        var messages = new[] { Placed(shop, "ok"), Placed(shop, "poison") };
        var consumer = BatchConsumer(shop, (batch, _) =>
            HasSku(batch, "poison") ? throw new InvalidOperationException("poison") : default);

        await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Assert.Equal(1, shop.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "success"));
        Assert.Equal(1, shop.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "retry"));
    }

    [Fact]
    public async Task The_batch_runs_in_one_process_span_that_names_its_size()
    {
        await using var shop = new ShopHarness();
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Sinew",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var messages = Enumerable.Range(0, 3).Select(_ => Placed(shop)).ToArray();

        // The listener sees every test in the process, so this consumer's name is the only thing that picks out its span.
        var name = "batch-span-" + Guid.NewGuid().ToString("N");
        var consumer = BatchConsumer(shop, configure: o => o.Name = name);

        await consumer.OnBatchAsync(Envelopes(messages), Ct);

        Activity[] processSpans;
        lock (spans)
        {
            processSpans = spans.Where(s => s.GetTagItem("messaging.consumer.group.name") as string == name).ToArray();
        }

        var span = Assert.Single(processSpans);
        Assert.Equal("process", span.GetTagItem("messaging.operation.type"));
        Assert.Equal(3, span.GetTagItem("messaging.batch.message_count"));
    }
}
