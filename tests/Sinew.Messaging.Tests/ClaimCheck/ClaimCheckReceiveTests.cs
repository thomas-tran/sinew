using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.ClaimChecks;

/// <summary>A consumer fetches the payload behind a reference before anything reads the message, and trusts neither the reference nor the store.</summary>
public class ClaimCheckReceiveTests
{
    private const string Header = "sinew-claimcheck";
    private const int Limit = 64 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MessageConsumer CheckedConsumer(ShopHarness shop, IClaimCheckStore? store, Action<MessageConsumerOptions>? configure = null) =>
        Consumer(shop, o =>
        {
            o.QuarantineRejected = true;
            o.ClaimCheck = store is null ? null : new ClaimCheck(store, new ClaimCheckOptions(), Limit, new MessagingTelemetry(shop.Meters));
            configure?.Invoke(o);
        });

    private static (SerializedMessage Message, IncomingEnvelope Envelope, string Name) Checked(ShopHarness shop, RecordingClaimCheckStore? store, int skuLength = 5000, int deliveryCount = 1)
    {
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), new string('s', skuLength), 1));
        var payload = message.Payload.ToArray();
        var name = Convert.ToHexStringLower(SHA256.HashData(payload));
        store?.Payloads.TryAdd(name, payload);
        return (message, WithReference(Envelope(message, deliveryCount), $"sha256:{name};{payload.Length}"), name);
    }

    private static IncomingEnvelope WithReference(IncomingEnvelope source, string reference, ReadOnlyMemory<byte> payload = default) => new()
    {
        Headers = new Dictionary<string, string>(source.Headers, StringComparer.Ordinal) { [Header] = reference },
        Payload = payload,
        DeliveryCount = source.DeliveryCount,
        Received = source.Received,
    };

    private static async Task<QuarantineRecord[]> QuarantinedAsync(ShopHarness shop)
    {
        await using var tx = await shop.InnerStore.BeginTransactionAsync(Ct);
        return (await ((IQuarantineTransaction)tx).ListQuarantineAsync(new QuarantineQuery(), Ct)).ToArray();
    }

    [Fact]
    public async Task The_handler_gets_the_message_as_if_it_had_travelled_whole()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, _) = Checked(shop, store);
        OrderPlaced? handled = null;
        var consumer = CheckedConsumer(shop, store).Handle<OrderPlaced>((m, _, _) =>
        {
            handled = m;
            return default;
        });

        var decision = await consumer.OnMessageAsync(envelope, Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(5000, handled?.Sku.Length);
        Assert.Equal(1, shop.Measure.Sum("sinew.claimcheck.payloads", "sinew.operation", "restore"));
    }

    [Fact]
    public async Task A_redelivery_that_travelled_whole_is_a_duplicate_of_one_that_was_checked_in()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (message, envelope, _) = Checked(shop, store);
        var runs = 0;
        var consumer = CheckedConsumer(shop, store).Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });

        await consumer.OnMessageAsync(envelope, Ct);
        var second = await consumer.OnMessageAsync(Envelope(message, 2), Ct);

        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_payload_that_is_gone_is_refused_and_quarantined_with_its_reference()
    {
        await using var shop = new ShopHarness();
        var (_, envelope, _) = Checked(shop, null);

        var decision = await CheckedConsumer(shop, new RecordingClaimCheckStore()).OnMessageAsync(envelope, Ct);

        Assert.Equal((SettlementKind.Reject, RejectReason.ClaimCheckMissing), (decision.Kind, decision.Reason));
        var record = Assert.Single(await QuarantinedAsync(shop));
        Assert.Equal(RejectReason.ClaimCheckMissing, record.Entry.Reason);
        Assert.NotNull(record.Entry.MessageId);
    }

    [Fact]
    public async Task A_payload_whose_bytes_changed_is_refused()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, name) = Checked(shop, store);
        store.Payloads[name][10] ^= 1;

        var decision = await CheckedConsumer(shop, store).OnMessageAsync(envelope, Ct);

        Assert.Equal((SettlementKind.Reject, RejectReason.ClaimCheckMismatch), (decision.Kind, decision.Reason));
    }

    [Fact]
    public async Task A_payload_shorter_than_the_reference_says_is_refused()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, name) = Checked(shop, store);
        store.Payloads[name] = store.Payloads[name][..100];

        var decision = await CheckedConsumer(shop, store).OnMessageAsync(envelope, Ct);

        Assert.Equal(RejectReason.ClaimCheckMismatch, decision.Reason);
    }

    [Fact]
    public async Task A_reference_to_more_than_the_receive_limit_is_refused_without_asking_the_store()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, _) = Checked(shop, store, Limit + 1);

        var decision = await CheckedConsumer(shop, store).OnMessageAsync(envelope, Ct);

        Assert.Equal(RejectReason.Oversize, decision.Reason);
        Assert.Empty(store.RequestedLimits);
    }

    [Fact]
    public async Task The_store_is_never_asked_for_more_than_the_reference_says()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (message, envelope, _) = Checked(shop, store);

        await CheckedConsumer(shop, store).Handle<OrderPlaced>((_, _, _) => default).OnMessageAsync(envelope, Ct);

        Assert.Equal([message.Payload.Length], store.RequestedLimits);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://attacker.example/payload")]
    [InlineData("sha256:../../secrets;10")]
    [InlineData("sha256:abc;10")]
    [InlineData("md5:0000000000000000000000000000000000000000000000000000000000000000;10")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000;-1")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000;0")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000; 10")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000;99999999999999999999")]
    [InlineData("sha256:ABCDEF0000000000000000000000000000000000000000000000000000000000;10")]
    [InlineData("sha256:0000000000000000000000000000000000000000000000000000000000000000;10;x")]
    public async Task A_reference_that_is_not_exactly_a_hash_and_a_length_is_refused_and_never_reaches_the_store(string reference)
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (message, _, _) = Checked(shop, store);

        var decision = await CheckedConsumer(shop, store).OnMessageAsync(WithReference(Envelope(message), reference), Ct);

        Assert.Equal((SettlementKind.Reject, RejectReason.InvalidClaimCheck), (decision.Kind, decision.Reason));
        Assert.Empty(store.RequestedLimits);
        if (reference.Length > 0)
        {
            Assert.DoesNotContain(reference, decision.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_message_with_both_a_reference_and_a_payload_is_refused()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (message, envelope, _) = Checked(shop, store);

        var decision = await CheckedConsumer(shop, store).OnMessageAsync(WithReference(envelope, envelope.Headers[Header], message.Payload), Ct);

        Assert.Equal(RejectReason.InvalidClaimCheck, decision.Reason);
    }

    [Fact]
    public async Task A_service_without_a_store_refuses_a_reference_and_can_replay_it_once_a_store_is_configured()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, _) = Checked(shop, store);
        var handled = 0;

        var refused = await CheckedConsumer(shop, null).OnMessageAsync(envelope, Ct);
        var consumer = CheckedConsumer(shop, store).Handle<OrderPlaced>((_, _, _) =>
        {
            handled++;
            return default;
        });
        var service = new QuarantineService(shop.InnerStore, _ => consumer, new MessagingTelemetry(shop.Meters));
        var record = Assert.Single(await QuarantinedAsync(shop));
        var outcome = await service.ReplayAsync(record.Entry.QuarantineId, "operator", Ct);

        Assert.Equal(RejectReason.ClaimCheckNotConfigured, refused.Reason);
        Assert.Equal(ReplayOutcome.Handled, outcome);
        Assert.Equal(1, handled);
    }

    [Fact]
    public async Task A_store_that_is_down_is_retried_and_only_then_rejected()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, first, _) = Checked(shop, store);
        var (_, last, _) = Checked(shop, store, deliveryCount: 5);
        store.Failure = new IOException("storage is down");
        var consumer = CheckedConsumer(shop, store);

        var retry = await consumer.OnMessageAsync(first, Ct);
        var exhausted = await consumer.OnMessageAsync(last, Ct);

        Assert.Equal(SettlementKind.RetryLater, retry.Kind);
        Assert.Equal((SettlementKind.Reject, RejectReason.RetriesExhausted), (exhausted.Kind, exhausted.Reason));
    }

    [Fact]
    public async Task Cancellation_while_fetching_is_not_a_failure_of_the_message()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var (_, envelope, _) = Checked(shop, store);
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CheckedConsumer(shop, store).OnMessageAsync(envelope, stopping.Token).AsTask());
    }

    [Fact]
    public async Task A_batch_restores_each_message_and_settles_a_missing_one_alone()
    {
        await using var shop = new ShopHarness();
        var store = new RecordingClaimCheckStore();
        var present = Checked(shop, store).Envelope;
        var missing = Checked(shop, null).Envelope;
        var whole = Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "small", 1)));
        var seen = new List<int>();
        var consumer = CheckedConsumer(shop, store).HandleBatch<OrderPlaced>((batch, _) =>
        {
            seen.AddRange(batch.Select(i => i.Message.Sku.Length));
            return default;
        });

        var decisions = await consumer.OnBatchAsync([present, missing, whole], Ct);

        Assert.Equal([5000, 5], seen);
        Assert.Equal([SettlementKind.Complete, SettlementKind.Reject, SettlementKind.Complete], decisions.Select(d => d.Kind));
        Assert.Equal(RejectReason.ClaimCheckMissing, decisions[1].Reason);
    }
}
