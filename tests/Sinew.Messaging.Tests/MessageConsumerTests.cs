using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests;

public class MessageConsumerTests
{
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

    private static MessageConsumer Consumer(ShopHarness shop, Action<MessageConsumerOptions>? configure = null)
    {
        var options = new MessageConsumerOptions { Name = "inventory" };
        configure?.Invoke(options);
        return new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, options, shop.Meters);
    }

    private static SerializedMessage Placed(ShopHarness shop, Guid? orderId = null, StageOptions? options = null) =>
        shop.Serializer.Serialize(new OrderPlaced(orderId ?? Guid.NewGuid(), "SKU-1", 2), options);

    private static async Task<IReadOnlyList<ClaimedOutboxMessage>> StagedRows(ShopHarness shop) =>
        await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);

    [Fact]
    public async Task OnMessage_runs_the_handler_and_completes()
    {
        await using var shop = new ShopHarness();
        var handled = new List<OrderPlaced>();
        var consumer = Consumer(shop).Handle<OrderPlaced>((m, _, _) =>
        {
            handled.Add(m);
            return default;
        });
        var message = Placed(shop);

        var decision = await consumer.OnMessageAsync(Envelope(message), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(new OrderPlaced(Guid.Parse(message.Header.OrderingKey!), "SKU-1", 2), Assert.Single(handled));
    }

    [Fact]
    public async Task OnMessage_commits_messages_staged_by_the_handler_with_causation_and_correlation_set()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop).Handle<OrderPlaced>(async (m, ctx, ct) =>
            await ctx.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct));
        var message = Placed(shop, options: new StageOptions { Tenant = "seller-42" });

        await consumer.OnMessageAsync(Envelope(message), TestContext.Current.CancellationToken);

        var row = Assert.Single(await StagedRows(shop));
        Assert.Equal("inventory", row.Message.Destination);
        Assert.True(EnvelopeFormat.TryRead(row.Message.Envelope.Span, out var header, out var error), error);
        Assert.Equal(message.Header.Id, header.CausationId);
        Assert.Equal(message.Header.CorrelationId, header.CorrelationId);
        Assert.Equal("seller-42", header.Tenant);
    }

    [Fact]
    public async Task OnMessage_for_a_duplicate_runs_the_handler_once_and_completes_both()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });
        var envelope = Envelope(Placed(shop));

        var first = await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);
        var second = await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, first.Kind);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, runs);
        Assert.Equal(1, shop.Measure.Sum("sinew.duplicates", "sinew.layer", "consumer"));
    }

    [Fact]
    public async Task OnMessage_when_the_same_id_arrives_with_a_different_payload_rejects_it_as_an_id_conflict()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });
        var original = Placed(shop);
        var tampered = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "OTHER", 9)) with { Header = original.Header };
        await consumer.OnMessageAsync(Envelope(original), TestContext.Current.CancellationToken);

        var decision = await consumer.OnMessageAsync(Envelope(tampered), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.IdConflict, decision.Reason);
        Assert.Equal(1, runs);
        Assert.Equal(0, shop.Measure.Sum("sinew.duplicates"));
    }

    [Fact]
    public async Task OnMessage_with_the_changed_payload_policy_runs_the_handler_again_and_then_dedupes_the_new_payload()
    {
        await using var shop = new ShopHarness();
        var seen = new List<string>();
        var consumer = Consumer(shop, o => o.Dedupe = DedupeStrategies.InboxAcceptingChangedPayload).Handle<OrderPlaced>((m, _, _) =>
        {
            seen.Add(m.Sku);
            return default;
        });
        var original = Placed(shop);
        var update = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "OTHER", 9)) with { Header = original.Header };
        await consumer.OnMessageAsync(Envelope(original), TestContext.Current.CancellationToken);

        var accepted = await consumer.OnMessageAsync(Envelope(update), TestContext.Current.CancellationToken);
        var redelivered = await consumer.OnMessageAsync(Envelope(update), TestContext.Current.CancellationToken);
        var stale = await consumer.OnMessageAsync(Envelope(original), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, accepted.Kind);
        Assert.Equal(SettlementKind.Complete, redelivered.Kind);
        Assert.Equal(["SKU-1", "OTHER", "SKU-1"], seen);
        Assert.Equal(SettlementKind.Complete, stale.Kind);
    }

    [Fact]
    public async Task OnMessage_with_the_changed_payload_policy_keeps_the_old_hash_when_the_handler_fails()
    {
        await using var shop = new ShopHarness();
        var fail = true;
        var consumer = Consumer(shop, o => o.Dedupe = DedupeStrategies.InboxAcceptingChangedPayload).Handle<OrderPlaced>((m, _, _) =>
            m.Sku == "OTHER" && fail ? throw new InvalidOperationException("boom") : default);
        var original = Placed(shop);
        var update = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "OTHER", 9)) with { Header = original.Header };
        await consumer.OnMessageAsync(Envelope(original), TestContext.Current.CancellationToken);

        var failed = await consumer.OnMessageAsync(Envelope(update), TestContext.Current.CancellationToken);
        fail = false;
        var retried = await consumer.OnMessageAsync(Envelope(update), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.RetryLater, failed.Kind);
        Assert.Equal(SettlementKind.Complete, retried.Kind);
        Assert.Equal(0, shop.Measure.Sum("sinew.duplicates"));
    }

    [Fact]
    public async Task OnMessage_when_the_handler_throws_rolls_back_everything_and_retries_later()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.RetryBaseDelay = TimeSpan.FromSeconds(2)).Handle<OrderPlaced>(async (m, ctx, ct) =>
        {
            await ctx.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct);
            throw new InvalidOperationException("database timeout");
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Equal(TimeSpan.FromSeconds(2), decision.Delay);
        Assert.Empty(await StagedRows(shop));
    }

    [Fact]
    public async Task OnMessage_after_a_failed_attempt_the_redelivery_handles_the_message_once()
    {
        await using var shop = new ShopHarness();
        var attempts = 0;
        var effects = 0;
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) =>
        {
            if (++attempts == 1)
            {
                throw new InvalidOperationException("transient");
            }

            effects++;
            return default;
        });
        var message = Placed(shop);

        var first = await consumer.OnMessageAsync(Envelope(message, 1), TestContext.Current.CancellationToken);
        var second = await consumer.OnMessageAsync(Envelope(message, 2), TestContext.Current.CancellationToken);
        var third = await consumer.OnMessageAsync(Envelope(message, 3), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(SettlementKind.Complete, third.Kind);
        Assert.Equal(1, effects);
    }

    [Fact]
    public async Task OnMessage_retry_delay_grows_with_the_delivery_count_up_to_the_maximum()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o =>
        {
            o.RetryBaseDelay = TimeSpan.FromSeconds(1);
            o.RetryMaxDelay = TimeSpan.FromSeconds(3);
            o.MaxDeliveryAttempts = 10;
        }).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("always"));
        var message = Placed(shop);

        var delays = new List<TimeSpan?>();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            delays.Add((await consumer.OnMessageAsync(Envelope(message, attempt), TestContext.Current.CancellationToken)).Delay);
        }

        Assert.Equal(new TimeSpan?[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3) }, delays);
    }

    [Fact]
    public async Task OnMessage_when_retries_are_exhausted_rejects_the_message()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.MaxDeliveryAttempts = 3)
            .Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("always"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), 3), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.RetriesExhausted, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_for_an_unknown_contract_rejects_it_without_running_a_handler()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("must not run"));
        var message = Placed(shop);
        var unknown = new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(message.Header with { Contract = new ContractKey("unknown.thing", 1) }),
            Payload = message.Payload,
            DeliveryCount = 1,
            Received = new StubReceived(),
        };

        var decision = await consumer.OnMessageAsync(unknown, TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.UnknownContract, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_for_a_malformed_envelope_rejects_it()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) => default);
        var envelope = new IncomingEnvelope
        {
            Headers = new Dictionary<string, string> { ["ce_type"] = "orders.order-placed" },
            Payload = new byte[] { 1 },
            DeliveryCount = 1,
            Received = new StubReceived(),
        };

        var decision = await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_for_a_message_whose_tenant_no_store_column_can_hold_rejects_it_as_an_invalid_envelope()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("must not run"));
        var message = Placed(shop);
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(message.Header)) { ["ce_tenant"] = new string('t', 200) };
        var envelope = new IncomingEnvelope { Headers = headers, Payload = message.Payload, DeliveryCount = 1, Received = new StubReceived() };

        var decision = await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_for_an_expired_message_rejects_it()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("must not run"));
        var message = Placed(shop, options: new StageOptions { ExpiresIn = TimeSpan.FromMinutes(1) });
        shop.Time.Advance(TimeSpan.FromMinutes(2));

        var decision = await consumer.OnMessageAsync(Envelope(message), TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.Expired, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_for_a_contract_without_a_handler_rejects_it()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.NoHandler, decision.Reason);
    }

    [Fact]
    public async Task OnMessage_with_an_idempotent_handler_strategy_keeps_no_record_and_runs_every_delivery()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = Consumer(shop, o => o.Dedupe = DedupeStrategies.HandlerIsIdempotent).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });
        var envelope = Envelope(Placed(shop));

        await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);
        await consumer.OnMessageAsync(envelope, TestContext.Current.CancellationToken);

        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task OnMessage_uses_a_pluggable_dedupe_strategy()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var strategy = new ScriptedDedupe(DedupeDecision.Duplicate);
        var consumer = Consumer(shop, o => o.Dedupe = strategy).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(0, runs);
        Assert.Equal(1, strategy.Calls);
    }

    [Fact]
    public async Task OnMessage_exposes_a_stable_idempotency_key_for_every_attempt()
    {
        await using var shop = new ShopHarness();
        var keys = new List<string>();
        var consumer = Consumer(shop, o => o.Dedupe = DedupeStrategies.HandlerIsIdempotent).Handle<OrderPlaced>((_, ctx, _) =>
        {
            keys.Add(ctx.IdempotencyKey);
            return default;
        });
        var message = Placed(shop);

        await consumer.OnMessageAsync(Envelope(message, 1), TestContext.Current.CancellationToken);
        await consumer.OnMessageAsync(Envelope(message, 2), TestContext.Current.CancellationToken);

        Assert.Equal(keys[0], keys[1]);
        Assert.Contains(message.Header.Id, keys[0], StringComparison.Ordinal);
        Assert.Contains("inventory", keys[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnMessage_when_cancelled_while_handling_lets_the_cancellation_propagate_so_the_broker_redelivers()
    {
        await using var shop = new ShopHarness();
        using var cts = new CancellationTokenSource();
        var consumer = Consumer(shop).Handle<OrderPlaced>(async (_, _, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await consumer.OnMessageAsync(Envelope(Placed(shop)), cts.Token));
    }

    [Fact]
    public async Task Receiver_with_the_consumer_as_sink_handles_a_message_end_to_end_through_the_relay_and_survives_a_resend()
    {
        await using var shop = new ShopHarness();
        var handled = new List<Guid>();
        var consumer = Consumer(shop).Handle<OrderPlaced>((m, _, _) =>
        {
            handled.Add(m.OrderId);
            return default;
        });
        var receiver = await shop.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = "orders" }, consumer, TestContext.Current.CancellationToken);
        await using var _ = receiver;
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        var orderId = Guid.NewGuid();
        await shop.StageAsync(new OrderPlaced(orderId, "SKU-1", 1));
        var crashing = shop.CreateRelay("relay-a");
        shop.Store.CrashOnNextMark = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await crashing.RunOnceAsync(TestContext.Current.CancellationToken));
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        await shop.CreateRelay("relay-b").RunOnceAsync(TestContext.Current.CancellationToken);

        var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (shop.Measure.Sum("sinew.duplicates") < 1 && !guard.IsCancellationRequested)
        {
            await Task.Yield();
        }

        Assert.Equal(new[] { orderId }, handled);
        Assert.Equal(1, shop.Measure.Sum("sinew.duplicates"));
    }

    private sealed class ScriptedDedupe(DedupeDecision decision) : IDedupeStrategy
    {
        public int Calls { get; private set; }

        public ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct)
        {
            Calls++;
            return new ValueTask<DedupeDecision>(decision);
        }
    }
}
