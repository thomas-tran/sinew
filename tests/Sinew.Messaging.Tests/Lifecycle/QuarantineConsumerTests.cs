using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Lifecycle;

/// <summary>A consumer with <see cref="MessageConsumerOptions.QuarantineRejected"/> parks every message it rejects, in its own transaction, before the transport settles.</summary>
public class QuarantineConsumerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MessageConsumer Quarantining(ShopHarness shop, Action<MessageConsumerOptions>? configure = null) =>
        Consumer(shop, o =>
        {
            o.QuarantineRejected = true;
            configure?.Invoke(o);
        });

    private static async Task<IReadOnlyList<QuarantineRecord>> Parked(CrashingStore store, QuarantineStatus? status = QuarantineStatus.Active)
    {
        await using var tx = await store.BeginTransactionAsync(CancellationToken.None);
        return await ((IQuarantineTransaction)tx).ListQuarantineAsync(new QuarantineQuery { Status = status }, CancellationToken.None);
    }

    [Fact]
    public async Task A_message_with_no_handler_is_rejected_and_parked_with_its_reason_payload_and_ids()
    {
        await using var shop = new ShopHarness();
        var message = Placed(shop);
        var consumer = Quarantining(shop);

        var decision = await consumer.OnMessageAsync(Envelope(message, 2), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        var record = Assert.Single(await Parked(shop.Store));
        Assert.Equal("inventory", record.Entry.Consumer);
        Assert.Equal(message.Header.Id, record.Entry.MessageId);
        Assert.Equal(RejectReason.NoHandler, record.Entry.Reason);
        Assert.Equal(decision.Description, record.Entry.Description);
        Assert.Equal(2, record.Entry.DeliveryCount);
        Assert.Equal(message.Payload, record.Entry.Payload);
        Assert.Equal(QuarantineStatus.Active, record.Status);
        Assert.Equal(1, shop.Measure.Sum("sinew.quarantine.added", "sinew.reason", RejectReason.NoHandler));
    }

    [Fact]
    public async Task A_message_whose_retries_are_exhausted_is_parked_after_the_failure_hook_and_the_handlers_work_is_rolled_back()
    {
        await using var shop = new ShopHarness();
        int? parkedWhenHookRan = null;
        var consumer = Quarantining(shop, o =>
        {
            o.MaxDeliveryAttempts = 1;
            o.OnFailed = async (_, _) => parkedWhenHookRan = (await Parked(shop.Store)).Count;
        }).Handle<OrderPlaced>(async (m, ctx, ct) =>
        {
            await ctx.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct);
            throw new InvalidOperationException("always");
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(RejectReason.RetriesExhausted, decision.Reason);
        Assert.Equal(0, parkedWhenHookRan);
        Assert.Equal(RejectReason.RetriesExhausted, Assert.Single(await Parked(shop.Store)).Entry.Reason);
        var staged = await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct);
        Assert.Empty(staged);
    }

    [Fact]
    public async Task A_message_that_will_be_retried_is_not_parked()
    {
        await using var shop = new ShopHarness();
        var consumer = Quarantining(shop).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("transient"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Empty(await Parked(shop.Store));
    }

    [Fact]
    public async Task Parking_is_off_unless_asked_for()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Empty(await Parked(shop.Store, status: null));
    }

    [Fact]
    public async Task A_message_whose_envelope_cannot_be_read_is_parked_without_a_message_id_and_keeps_its_headers()
    {
        await using var shop = new ShopHarness();
        var consumer = Quarantining(shop);
        var garbled = new IncomingEnvelope
        {
            Headers = new Dictionary<string, string> { ["x-custom"] = "kept" },
            Payload = new byte[] { 1, 2, 3 },
            DeliveryCount = 1,
            NativeSubject = "orders.placed",
            Received = new SpyReceived(),
        };

        var decision = await consumer.OnMessageAsync(garbled, Ct);

        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
        var record = Assert.Single(await Parked(shop.Store));
        Assert.Null(record.Entry.MessageId);
        Assert.True(QuarantineEnvelope.TryRead(record.Entry.Envelope, record.Entry.Payload, 1, new SpyReceived(), out var back));
        Assert.Equal("kept", back.Headers["x-custom"]);
        Assert.Equal("orders.placed", back.NativeSubject);
        Assert.Equal(new byte[] { 1, 2, 3 }, back.Payload.ToArray());
    }

    [Fact]
    public void The_stored_envelope_keeps_every_broker_property()
    {
        var original = new IncomingEnvelope
        {
            Headers = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" },
            Payload = new byte[] { 9 },
            DeliveryCount = 4,
            Partition = "p-3",
            Offset = 42,
            NativeMessageId = "native-id",
            NativeCorrelationId = "native-corr",
            NativeSubject = "subject",
            NativeRoutingKey = "devices.pump-7.temperature",
            NativeContentType = "application/json",
            Received = new SpyReceived(),
        };

        var bytes = QuarantineEnvelope.Write(original);
        Assert.True(QuarantineEnvelope.TryRead(bytes, original.Payload.ToArray(), 7, new SpyReceived(), out var back));

        Assert.Equal(original.Headers, back.Headers);
        Assert.Equal("p-3", back.Partition);
        Assert.Equal(42, back.Offset);
        Assert.Equal("native-id", back.NativeMessageId);
        Assert.Equal("native-corr", back.NativeCorrelationId);
        Assert.Equal("subject", back.NativeSubject);
        Assert.Equal("devices.pump-7.temperature", back.NativeRoutingKey);
        Assert.Equal("application/json", back.NativeContentType);
        Assert.Equal(7, back.DeliveryCount);
    }

    [Fact]
    public void A_stored_envelope_that_is_not_ours_is_refused_not_guessed_at()
    {
        Assert.False(QuarantineEnvelope.TryRead(new byte[] { 1, 2, 3 }, Array.Empty<byte>(), 1, new SpyReceived(), out _));
        Assert.False(QuarantineEnvelope.TryRead("{\"v\":99,\"headers\":{}}"u8.ToArray(), Array.Empty<byte>(), 1, new SpyReceived(), out _));
    }

    [Fact]
    public async Task A_redelivered_rejection_is_parked_once()
    {
        await using var shop = new ShopHarness();
        var consumer = Quarantining(shop);
        var envelope = Envelope(Placed(shop));

        var first = await consumer.OnMessageAsync(envelope, Ct);
        var second = await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(SettlementKind.Reject, first.Kind);
        Assert.Equal(SettlementKind.Reject, second.Kind);
        Assert.Single(await Parked(shop.Store));
        Assert.Equal(1, shop.Measure.Sum("sinew.quarantine.added"));
    }

    [Fact]
    public async Task When_parking_fails_the_exception_reaches_the_receiver_and_the_message_is_not_rejected()
    {
        await using var shop = new ShopHarness();
        var store = new QuarantineWrapperStore(shop.InnerStore) { FailAdd = true };
        var consumer = new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory", QuarantineRejected = true }, shop.Meters);

        // A reject settles as a delete on some brokers. Losing the message because the record could not be written is the one outcome to avoid.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct));
    }

    [Fact]
    public async Task A_store_without_quarantine_support_fails_with_an_error_that_says_so()
    {
        await using var shop = new ShopHarness();
        var store = new QuarantineWrapperStore(shop.InnerStore) { Support = false };
        var consumer = new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory", QuarantineRejected = true }, shop.Meters);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct));

        Assert.Contains("does not support quarantine", error.Message, StringComparison.Ordinal);
        Assert.Contains("QuarantineRejected", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_storeless_consumer_cannot_park()
    {
        await using var shop = new ShopHarness();

        var error = Assert.Throws<ArgumentException>(() =>
            new MessageConsumer(null, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "audit", UseMessageStore = false, QuarantineRejected = true }));

        Assert.Contains("no message store", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Forwards to a real store, optionally without quarantine support or with a quarantine that fails.</summary>
    internal sealed class QuarantineWrapperStore(IMessageStore inner) : IMessageStore
    {
        public bool Support { get; set; } = true;

        public bool FailAdd { get; set; }

        public ILeaseStore Leases => inner.Leases;

        public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
        {
            var tx = await inner.BeginTransactionAsync(ct);
            return Support ? new FailingQuarantineTransaction(tx, FailAdd) : new PlainTransaction(tx);
        }

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
    }

    private class PlainTransaction : IStoreTransaction
    {
        private readonly IStoreTransaction inner;

        public PlainTransaction(IStoreTransaction inner) => this.inner = inner;

        public ValueTask StageAsync(OutboxMessage message, CancellationToken ct) => inner.StageAsync(message, ct);

        public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => inner.CancelStagedAsync(messageId, tenant, ct);

        public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct) => inner.RecordInboxAsync(entry, ct);

        public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => inner.LoadSagaAsync(key, ct);

        public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => inner.InsertSagaAsync(record, ct);

        public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct) => inner.UpdateSagaAsync(record, expectedVersion, ct);

        public ValueTask CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class FailingQuarantineTransaction : PlainTransaction, IQuarantineTransaction
    {
        private readonly IStoreTransaction inner;
        private readonly bool failAdd;

        public FailingQuarantineTransaction(IStoreTransaction inner, bool failAdd)
            : base(inner)
        {
            this.inner = inner;
            this.failAdd = failAdd;
        }

        public ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct) =>
            failAdd ? throw new InvalidOperationException("database down") : ((IQuarantineTransaction)inner).AddQuarantineAsync(entry, ct);

        public ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct) =>
            ((IQuarantineTransaction)inner).ListQuarantineAsync(query, ct);

        public ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct) =>
            ((IQuarantineTransaction)inner).GetQuarantineAsync(quarantineId, ct);

        public ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, string resolvedBy, string? note, CancellationToken ct) =>
            ((IQuarantineTransaction)inner).ResolveQuarantineAsync(quarantineId, status, resolvedBy, note, ct);
    }
}
