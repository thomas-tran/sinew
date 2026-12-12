using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Checkout;

/// <summary>Runs the checkout saga of architecture section 7.8 as executable scenarios: happy path, cancellation, timeout, late and duplicate replies, and races.</summary>
public class CheckoutSagaTests
{
    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    /// <summary>The Orders service: a consumer with the checkout saga, over an in-memory store.</summary>
    private sealed class Orders : IAsyncDisposable
    {
        private long _fence;

        public Orders(Action<MessageConsumerOptions>? configure = null, Action<SagaOptions>? sagaConfigure = null)
        {
            Shop = new ShopHarness(contracts: CheckoutContracts.Registry());
            var options = new MessageConsumerOptions { Name = "orders" };
            configure?.Invoke(options);
            var sagaOptions = new SagaOptions();
            sagaConfigure?.Invoke(sagaOptions);
            Consumer = new MessageConsumer(Shop.Store, Shop.Serializer, Shop.Stager, Shop.Time, options, Shop.Meters);
            new SagaHost(Shop.Time, sagaOptions, Shop.Meters).Add(CheckoutSaga.Definition()).Register(Consumer);
        }

        public ShopHarness Shop { get; }

        public MessageConsumer Consumer { get; }

        public SerializedMessage Make<T>(T message)
            where T : notnull =>
            Shop.Serializer.Serialize(message);

        public ValueTask<SettlementDecision> DeliverSerializedAsync(SerializedMessage message, int deliveryCount = 1) =>
            Consumer.OnMessageAsync(Envelope(message.Header, message.Payload, deliveryCount), CancellationToken.None);

        public ValueTask<SettlementDecision> DeliverAsync<T>(T message)
            where T : notnull =>
            DeliverSerializedAsync(Make(message));

        public ValueTask<SettlementDecision> DeliverRowAsync(OutboxMessage row)
        {
            Assert.True(EnvelopeFormat.TryRead(row.Envelope.Span, out var header, out var error), error);
            return Consumer.OnMessageAsync(Envelope(header, row.Payload, 1), CancellationToken.None);
        }

        /// <summary>Everything the saga staged and the relay could send now, in order. Each row is returned once.</summary>
        public async Task<List<OutboxMessage>> DrainAsync()
        {
            var fence = Interlocked.Increment(ref _fence);
            var rows = await Shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", fence, 1000, TimeSpan.FromMinutes(1)), CancellationToken.None);
            await Shop.Store.MarkSentAsync(rows, fence, CancellationToken.None);
            return rows.Select(r => r.Message).ToList();
        }

        public async Task<SagaRecord?> LoadAsync(Guid orderId)
        {
            await using var tx = await Shop.Store.BeginTransactionAsync(CancellationToken.None);
            return await tx.LoadSagaAsync(new SagaKey(null, CheckoutSaga.Name, orderId.ToString("D")), CancellationToken.None);
        }

        public async Task<CheckoutState> StateAsync(Guid orderId)
        {
            var record = await LoadAsync(orderId);
            return System.Text.Json.JsonSerializer.Deserialize(record!.State.Span, CheckoutJsonContext.Default.CheckoutState)!;
        }

        public ValueTask DisposeAsync() => Shop.DisposeAsync();

        private static IncomingEnvelope Envelope(EnvelopeHeader header, ReadOnlyMemory<byte> payload, int deliveryCount) => new()
        {
            Headers = CloudEventsHeaders.Write(header),
            Payload = payload,
            DeliveryCount = deliveryCount,
            Received = new StubReceived(),
        };
    }

    /// <summary>Makes the first saga update of the store fail with a version conflict, as a concurrent writer would.</summary>
    private sealed class ConflictOnceStore(IMessageStore inner) : IMessageStore
    {
        public bool ConflictNextUpdate { get; set; }

        public ILeaseStore Leases => inner.Leases;

        public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) =>
            new Transaction(await inner.BeginTransactionAsync(ct), this);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
            inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);

        private sealed class Transaction(IStoreTransaction inner, ConflictOnceStore owner) : IStoreTransaction
        {
            public ValueTask StageAsync(OutboxMessage message, CancellationToken ct) => inner.StageAsync(message, ct);

            public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => inner.CancelStagedAsync(messageId, tenant, ct);

            public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct) => inner.RecordInboxAsync(entry, ct);

            public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => inner.LoadSagaAsync(key, ct);

            public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => inner.InsertSagaAsync(record, ct);

            public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct)
            {
                if (owner.ConflictNextUpdate)
                {
                    owner.ConflictNextUpdate = false;
                    throw new SagaConflictException(record.Key, "injected conflict");
                }

                return inner.UpdateSagaAsync(record, expectedVersion, ct);
            }

            public ValueTask CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(3, SettlementKind.Complete, 1, 1)]
    [InlineData(0, SettlementKind.RetryLater, 0, 0)]
    public async Task A_version_conflict_is_retried_inline_before_anything_is_staged(int conflictRetries, SettlementKind expected, int stagedAuthorizations, int conflicts)
    {
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var store = new ConflictOnceStore(shop.Store);
        var consumer = new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);
        new SagaHost(shop.Time, new SagaOptions { ConflictRetries = conflictRetries }, shop.Meters).Add(CheckoutSaga.Definition()).Register(consumer);
        var orderId = NewOrder();
        await Deliver(consumer, shop, new OrderPlaced(orderId, "SKU-1", 1));
        store.ConflictNextUpdate = true;

        var decision = await Deliver(consumer, shop, new StockReserved(orderId));

        Assert.Equal(expected, decision.Kind);
        var staged = await shop.InnerStore.ClaimOutboxAsync(new OutboxClaim(0, "probe", 9, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);
        Assert.Equal(stagedAuthorizations, staged.Count(r => r.Message.MessageType == "payments.authorize-payment"));
        Assert.Equal(conflicts, shop.Measure.Sum("sinew.saga.conflicts"));
    }

    [Fact]
    public async Task A_late_message_is_counted_once_when_its_update_conflicts_and_is_retried_inline()
    {
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var store = new ConflictOnceStore(shop.Store);
        var consumer = new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);
        new SagaHost(shop.Time, new SagaOptions(), shop.Meters).Add(CheckoutSaga.Definition()).Register(consumer);
        var orderId = NewOrder();
        await Deliver(consumer, shop, new OrderPlaced(orderId, "SKU-1", 1));
        await Deliver(consumer, shop, new StockReservationFailed(orderId));
        store.ConflictNextUpdate = true;

        var decision = await Deliver(consumer, shop, new PaymentAuthorized(orderId));

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(1, shop.Measure.Sum("sinew.saga.conflicts"));
        Assert.Equal(1, shop.Measure.Sum("sinew.saga.late_messages"));
    }

    [Fact]
    public async Task A_timeout_is_counted_once_when_its_update_conflicts_and_is_retried_inline()
    {
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var store = new ConflictOnceStore(shop.Store);
        var consumer = new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);
        new SagaHost(shop.Time, new SagaOptions(), shop.Meters).Add(CheckoutSaga.Definition()).Register(consumer);
        var orderId = NewOrder();
        await Deliver(consumer, shop, new OrderPlaced(orderId, "SKU-1", 1));
        shop.Time.Advance(CheckoutSaga.Timeout);
        var row = Assert.Single(await shop.InnerStore.ClaimOutboxAsync(new OutboxClaim(0, "probe", 9, 100, TimeSpan.FromMinutes(1)), CancellationToken.None), r => r.Message.MessageType == SagaContracts.TimeoutWireName);
        Assert.True(EnvelopeFormat.TryRead(row.Message.Envelope.Span, out var header, out var error), error);
        store.ConflictNextUpdate = true;

        var decision = await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = CloudEventsHeaders.Write(header), Payload = row.Message.Payload, DeliveryCount = 1, Received = new StubReceived() },
            CancellationToken.None);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(1, shop.Measure.Sum("sinew.saga.conflicts"));
        Assert.Equal(1, shop.Measure.Sum("sinew.saga.timeouts"));
    }

    [Fact]
    public async Task A_stored_state_that_is_the_json_value_null_fails_the_message_and_is_not_replaced_by_a_new_state()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await using (var tx = await orders.Shop.Store.BeginTransactionAsync(CancellationToken.None))
        {
            await tx.InsertSagaAsync(
                new SagaRecord { Key = new SagaKey(null, CheckoutSaga.Name, orderId.ToString("D")), Id = Guid.NewGuid(), Version = 0, State = "null"u8.ToArray() },
                CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }

        var decision = await orders.DeliverAsync(new StockReserved(orderId));

        Assert.NotEqual(SettlementKind.Complete, decision.Kind);
        var record = (await orders.LoadAsync(orderId))!;
        Assert.Equal("null", System.Text.Encoding.UTF8.GetString(record.State.Span));
    }

    [Fact]
    public async Task Register_refuses_a_saga_with_a_timeout_when_the_timeout_contract_is_not_registered()
    {
        await using var shop = new ShopHarness();
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);

        var ex = Assert.Throws<InvalidOperationException>(() => new SagaHost(shop.Time).Add(CheckoutSaga.Definition()).Register(consumer));

        Assert.Contains("AddSagaTimeouts", ex.Message, StringComparison.Ordinal);
        Assert.Contains(CheckoutSaga.Name, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Register_refuses_a_saga_with_a_timeout_and_no_timeout_handler()
    {
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);
        var definition = new SagaDefinition<CheckoutSaga, CheckoutState>("quiet", static () => new CheckoutSaga(), CheckoutJsonContext.Default.CheckoutState)
        {
            Timeout = TimeSpan.FromMinutes(1),
        }
        .StartedBy<OrderPlaced>(static m => m.OrderId.ToString("D"), static (saga, m) => saga.Handle(m));

        var ex = Assert.Throws<InvalidOperationException>(() => new SagaHost(shop.Time).Add(definition).Register(consumer));

        Assert.Contains("OnTimeout", ex.Message, StringComparison.Ordinal);
    }

    private static ValueTask<SettlementDecision> Deliver<T>(MessageConsumer consumer, ShopHarness shop, T message)
        where T : notnull
    {
        var serialized = shop.Serializer.Serialize(message);
        return consumer.OnMessageAsync(new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(serialized.Header),
            Payload = serialized.Payload,
            DeliveryCount = 1,
            Received = new StubReceived(),
        }, CancellationToken.None);
    }

    private static Guid NewOrder() => Guid.NewGuid();

    private static string[] Types(IEnumerable<OutboxMessage> rows) => rows.Select(r => r.MessageType).ToArray();

    [Fact]
    public async Task Order_placed_starts_the_saga_reserves_stock_and_schedules_the_timeout()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();

        var decision = await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        var staged = await orders.DrainAsync();
        Assert.Equal(["inventory.reserve-stock"], Types(staged));
        var state = await orders.StateAsync(orderId);
        Assert.Equal("Placed", state.Stage);
        var record = (await orders.LoadAsync(orderId))!;
        Assert.Equal(SagaStatus.Active, record.Status);
        Assert.NotNull(record.TimeoutId);
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.saga.started"));

        orders.Shop.Time.Advance(CheckoutSaga.Timeout);
        var timeout = Assert.Single(await orders.DrainAsync());
        Assert.Equal(SagaContracts.TimeoutWireName, timeout.MessageType);
        Assert.Equal(record.TimeoutId, timeout.MessageId);
    }

    [Fact]
    public async Task Happy_path_runs_from_order_placed_to_shipped_and_leaves_a_tombstone()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();

        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReserved(orderId));
        await orders.DeliverAsync(new PaymentAuthorized(orderId));
        await orders.DeliverAsync(new OrderShipped(orderId));

        var staged = await orders.DrainAsync();
        Assert.Equal(["inventory.reserve-stock", "payments.authorize-payment", "orders.order-confirmed"], Types(staged));
        var record = (await orders.LoadAsync(orderId))!;
        Assert.Equal(SagaStatus.Completed, record.Status);
        Assert.Equal("Shipped", (await orders.StateAsync(orderId)).Stage);
        Assert.Equal(orders.Shop.Time.GetUtcNow() + TimeSpan.FromDays(7), record.PurgeAfter);
        Assert.Equal(3, record.Version);
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.saga.completed"));

        orders.Shop.Time.Advance(CheckoutSaga.Timeout);
        Assert.Empty(await orders.DrainAsync());
    }

    [Fact]
    public async Task Out_of_stock_cancels_the_order_with_a_reason_and_cancels_the_timeout()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();

        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReservationFailed(orderId));

        var staged = await orders.DrainAsync();
        Assert.Equal(["inventory.reserve-stock", "orders.order-cancelled"], Types(staged));
        Assert.Equal(SagaStatus.Completed, (await orders.LoadAsync(orderId))!.Status);
        orders.Shop.Time.Advance(CheckoutSaga.Timeout);
        Assert.Empty(await orders.DrainAsync());
    }

    [Fact]
    public async Task Timeout_releases_the_stock_and_the_release_confirmation_cancels_the_order()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReserved(orderId));
        await orders.DrainAsync();

        orders.Shop.Time.Advance(CheckoutSaga.Timeout);
        var timeout = Assert.Single(await orders.DrainAsync());
        var decision = await orders.DeliverRowAsync(timeout);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(["inventory.release-stock"], Types(await orders.DrainAsync()));
        Assert.Equal("Compensating", (await orders.StateAsync(orderId)).Stage);
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.saga.timeouts"));

        await orders.DeliverAsync(new StockReleased(orderId));

        var cancelled = Assert.Single(await orders.DrainAsync());
        Assert.Equal("orders.order-cancelled", cancelled.MessageType);
        var state = await orders.StateAsync(orderId);
        Assert.Equal("Cancelled", state.Stage);
        Assert.Equal("timeout", state.CancelReason);
        Assert.Equal(SagaStatus.Completed, (await orders.LoadAsync(orderId))!.Status);
    }

    [Fact]
    public async Task Timeout_that_arrives_after_the_order_shipped_is_stale_and_changes_nothing()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReserved(orderId));
        await orders.DeliverAsync(new PaymentAuthorized(orderId));
        await orders.DrainAsync();
        orders.Shop.Time.Advance(CheckoutSaga.Timeout);
        var timeout = Assert.Single(await orders.DrainAsync()); // The relay claimed it before the order completed, so it cannot be cancelled any more.
        await orders.DeliverAsync(new OrderShipped(orderId));
        var before = (await orders.LoadAsync(orderId))!;

        var decision = await orders.DeliverRowAsync(timeout);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(before.Version, (await orders.LoadAsync(orderId))!.Version);
        Assert.Empty(await orders.DrainAsync());
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.saga.timeout.stale"));
        Assert.Equal(0, orders.Shop.Measure.Sum("sinew.saga.timeouts"));
    }

    [Fact]
    public async Task Payment_authorized_after_the_order_was_cancelled_is_voided_from_the_tombstone()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReservationFailed(orderId));
        await orders.DrainAsync();

        var decision = await orders.DeliverAsync(new PaymentAuthorized(orderId));

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(["payments.void-payment"], Types(await orders.DrainAsync()));
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.saga.late_messages"));
        Assert.Equal(SagaStatus.Completed, (await orders.LoadAsync(orderId))!.Status);
    }

    [Fact]
    public async Task Stock_reserved_after_the_cancellation_started_gives_the_stock_back()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new PaymentDeclined(orderId));
        await orders.DrainAsync();

        await orders.DeliverAsync(new StockReserved(orderId));

        Assert.Equal(["inventory.release-stock"], Types(await orders.DrainAsync()));
    }

    [Fact]
    public async Task Payment_authorized_after_the_tombstone_was_purged_is_voided_by_the_not_found_handler()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        await orders.DeliverAsync(new StockReservationFailed(orderId));
        await orders.DrainAsync();
        var late = orders.Make(new PaymentAuthorized(orderId));
        orders.Shop.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal(1, await orders.Shop.Store.PurgeSagasAsync(100, CancellationToken.None));

        var decision = await orders.DeliverSerializedAsync(late);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(["payments.void-payment"], Types(await orders.DrainAsync()));
        Assert.Null(await orders.LoadAsync(orderId));
    }

    [Fact]
    public async Task A_message_that_overtakes_its_starter_is_retried_within_the_window_without_creating_an_instance()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();

        var decision = await orders.DeliverAsync(new StockReserved(orderId));

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Null(await orders.LoadAsync(orderId));
        Assert.Empty(await orders.DrainAsync());

        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 1));
        var retried = await orders.DeliverAsync(new StockReserved(orderId));

        Assert.Equal(SettlementKind.Complete, retried.Kind);
        Assert.Equal("StockReserved", (await orders.StateAsync(orderId)).Stage);
    }

    [Fact]
    public async Task A_message_without_an_instance_and_without_a_not_found_handler_is_rejected_after_the_window()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();
        var message = orders.Make(new StockReserved(orderId));
        orders.Shop.Time.Advance(TimeSpan.FromMinutes(3));

        var decision = await orders.DeliverSerializedAsync(message);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal("SagaNotFound", decision.Reason);
    }

    [Fact]
    public async Task The_rejection_of_a_message_without_an_instance_does_not_quote_the_correlation_id()
    {
        // F6: the description goes to the broker's dead-letter reason and the quarantine record; the ID may be a business identifier.
        await using var orders = new Orders();
        var orderId = NewOrder();
        var message = orders.Make(new StockReserved(orderId));
        orders.Shop.Time.Advance(TimeSpan.FromMinutes(3));

        var decision = await orders.DeliverSerializedAsync(message);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.DoesNotContain(orderId.ToString(), decision.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_redelivered_reply_changes_the_saga_once_even_without_the_inbox()
    {
        await using var orders = new Orders(o => o.Dedupe = DedupeStrategies.HandlerIsIdempotent);
        var orderId = NewOrder();
        await orders.DeliverAsync(new OrderPlaced(orderId, "SKU-1", 2));
        var reply = orders.Make(new StockReserved(orderId));

        await orders.DeliverSerializedAsync(reply);
        await orders.DeliverSerializedAsync(reply, 2);

        Assert.Equal(["inventory.reserve-stock", "payments.authorize-payment"], Types(await orders.DrainAsync()));
        Assert.Equal(1, (await orders.LoadAsync(orderId))!.Version);
        Assert.Equal(1, orders.Shop.Measure.Sum("sinew.duplicates", "sinew.layer", "saga"));
    }

    [Fact]
    public async Task Two_starters_for_one_order_at_once_create_one_instance_and_one_reservation()
    {
        await using var orders = new Orders();
        var orderId = NewOrder();

        var decisions = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => DeliverUntilSettledAsync(orders, new OrderPlaced(orderId, "SKU-1", 1)))));

        Assert.All(decisions, d => Assert.Equal(SettlementKind.Complete, d.Kind));
        Assert.Equal(["inventory.reserve-stock"], Types(await orders.DrainAsync()));
    }

    [Fact]
    public async Task Concurrent_replies_to_one_order_start_compensation_exactly_once()
    {
        await using var orders = new Orders();
        var orderIds = Enumerable.Range(0, 30).Select(_ => NewOrder()).ToArray();
        foreach (var id in orderIds)
        {
            await orders.DeliverAsync(new OrderPlaced(id, "SKU-1", 1));
        }

        await orders.DrainAsync();
        await Task.WhenAll(orderIds.SelectMany(id => new object[] { new PaymentDeclined(id), new PaymentDeclined(id) })
            .Select(message => Task.Run(() => DeliverUntilSettledAsync(orders, message))));

        var releases = (await orders.DrainAsync()).Where(r => r.MessageType == "inventory.release-stock").ToList();
        Assert.Equal(30, releases.Count);
        foreach (var id in orderIds)
        {
            Assert.Equal("Compensating", (await orders.StateAsync(id)).Stage);
        }
    }

    private static async Task<SettlementDecision> DeliverUntilSettledAsync(Orders orders, object message)
    {
        // A conflict that the store reports only at commit comes back as RetryLater; the broker would redeliver, so do the same.
        var serialized = message switch
        {
            OrderPlaced m => orders.Make(m),
            PaymentDeclined m => orders.Make(m),
            _ => throw new InvalidOperationException("Unsupported message in the test driver."),
        };
        var decision = default(SettlementDecision);
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            decision = await orders.DeliverSerializedAsync(serialized, attempt);
            if (decision.Kind != SettlementKind.RetryLater)
            {
                break;
            }

            await Task.Yield();
        }

        return decision;
    }
}
