using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Lifecycle;

/// <summary>A consumer with no message store: no transaction, no inbox; its only dedupe is that the handler is idempotent.</summary>
public class StorelessConsumerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A store that fails the test if anything touches it.</summary>
    private sealed class ForbiddenStore : IMessageStore
    {
        public ILeaseStore Leases => throw Touched();

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => throw Touched();

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => throw Touched();

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => throw Touched();

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => throw Touched();

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => throw Touched();

        private static InvalidOperationException Touched() => new("A store-less consumer touched the store.");
    }

    private static MessageConsumer Storeless(ShopHarness shop, Action<MessageConsumerOptions>? configure = null, IMessageStore? store = null)
    {
        var options = new MessageConsumerOptions { Name = "audit", UseMessageStore = false };
        configure?.Invoke(options);
        return new MessageConsumer(store, shop.Serializer, shop.Stager, shop.Time, options, shop.Meters);
    }

    [Fact]
    public async Task A_storeless_consumer_runs_the_handler_and_completes_without_opening_a_transaction()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = Storeless(shop, store: new ForbiddenStore()).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_storeless_consumer_needs_no_store_at_all()
    {
        await using var shop = new ShopHarness();
        var consumer = Storeless(shop).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
    }

    [Fact]
    public async Task A_storeless_consumer_runs_the_handler_again_for_a_duplicate_because_the_handler_is_the_dedupe()
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = Storeless(shop).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });
        var envelope = Envelope(Placed(shop));

        await consumer.OnMessageAsync(envelope, Ct);
        await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task The_context_of_a_storeless_consumer_refuses_the_transaction_with_a_clear_error()
    {
        await using var shop = new ShopHarness();
        InvalidOperationException? error = null;
        var consumer = Storeless(shop).Handle<OrderPlaced>((_, context, _) =>
        {
            error = Assert.Throws<InvalidOperationException>(() => context.Transaction);
            return default;
        });

        await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.NotNull(error);
        Assert.Contains("store-less", error.Message, StringComparison.Ordinal);
        Assert.Contains("audit", error.Message, StringComparison.Ordinal);
        Assert.Contains("UseMessageStore", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staging_from_a_storeless_consumer_fails_with_a_clear_error_and_the_message_is_retried()
    {
        await using var shop = new ShopHarness();
        var consumer = Storeless(shop).Handle<OrderPlaced>(async (m, context, ct) =>
            await context.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        // The handler's exception goes through the failure policy like any other; the error text is in the log and the hook context.
        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Equal(typeof(InvalidOperationException).FullName, decision.Properties?["exception.type"]);
    }

    [Fact]
    public async Task The_clear_error_names_the_consumer_and_the_fix_when_staging()
    {
        await using var shop = new ShopHarness();
        Exception? error = null;
        var consumer = Storeless(shop, o => o.OnFailed = (context, _) =>
        {
            error = context.Exception;
            return default;
        }).Handle<OrderPlaced>(async (m, context, ct) =>
            await context.StageAsync(new ReserveStock(m.OrderId, m.Sku, m.Quantity), null, ct));

        await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("audit", error.Message, StringComparison.Ordinal);
        Assert.Contains("cannot stage", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_storeless_consumer_refuses_a_dedupe_strategy_that_needs_a_store()
    {
        await using var shop = new ShopHarness();

        var error = Assert.Throws<ArgumentException>(() => Storeless(shop, o => o.Dedupe = new CustomDedupe()));

        Assert.Contains("no message store", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_consumer_that_uses_the_store_needs_one()
    {
        await using var shop = new ShopHarness();

        Assert.Throws<ArgumentNullException>(() =>
            new MessageConsumer(null, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory" }));
    }

    [Fact]
    public async Task A_storeless_consumer_still_runs_hooks_and_the_failure_policy()
    {
        await using var shop = new ShopHarness();
        var hooks = new List<string>();
        var consumer = Storeless(shop, o =>
        {
            o.OnSucceeded = (_, _) =>
            {
                hooks.Add("onSucceeded");
                return default;
            };
            o.FailurePolicy = FailurePolicies.BrokerManaged;
        }).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(["onSucceeded"], hooks);
    }

    private sealed class CustomDedupe : IDedupeStrategy
    {
        public ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct) =>
            new(DedupeDecision.Proceed);
    }
}
