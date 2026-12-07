using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.Tests.Encryption;

/// <summary>Keeps every formatted log line and the exception text, so a test can search them for leaked content.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly ConcurrentQueue<LogLevel> _levels = new();

    public IReadOnlyCollection<string> Lines => _lines.ToArray();

    public IReadOnlyCollection<LogLevel> Levels => _levels.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _levels.Enqueue(logLevel);
        _lines.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " " + exception));
    }
}

/// <summary>The whole in-memory path with encryption on: stage, outbox row, relay, transport, consumer.</summary>
public class EncryptedFlowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MessageKey _k1 = MessageKey.Generate("k1");
    private readonly MessageKey _k2 = MessageKey.Generate("k2");

    private static ContractRegistry Registry() => new ContractRegistryBuilder()
        .Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, "orders", orderingKey: m => m.OrderId.ToString(), encrypt: true)
        .Add(Contracts.ReserveStockName, 1, ShopJsonContext.Default.ReserveStock, "inventory")
        .Build();

    private static OrderPlaced Order() => new(Guid.NewGuid(), "SKU-SECRET-1", 2);

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static IncomingEnvelope Envelope(EnvelopeHeader header, byte[] payload, int deliveryCount = 1) => new()
    {
        Headers = CloudEventsHeaders.Write(header),
        Payload = payload,
        DeliveryCount = deliveryCount,
        Received = new StubReceived(),
    };

    private static MessageConsumer Consumer(ShopHarness shop, List<OrderPlaced> handled, CapturingLogger<MessageConsumer>? logger = null) =>
        new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory" }, shop.Meters, logger)
            .Handle<OrderPlaced>((m, _, _) =>
            {
                handled.Add(m);
                return default;
            });

    private static async Task<OutboxMessage> OnlyOutboxRowAsync(ShopHarness shop) =>
        Assert.Single(await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct)).Message;

    [Fact]
    public async Task The_stored_outbox_row_holds_no_plaintext_in_the_payload_or_the_envelope()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));

        await shop.StageAsync(Order(), new StageOptions { Tenant = "seller-42" });

        var row = await OnlyOutboxRowAsync(shop);
        Assert.Equal(-1, row.Payload.Span.IndexOf("SKU-SECRET-1"u8));
        Assert.Equal(-1, row.Envelope.Span.IndexOf("SKU-SECRET-1"u8));
        Assert.Equal(-1, row.Payload.Span.IndexOf("sku"u8));
        Assert.Contains("\"sinewenckeyid\":\"k1\"", Encoding.UTF8.GetString(row.Envelope.ToArray()), StringComparison.Ordinal);
        Assert.Equal(PayloadHash.Compute(row.Payload.Span), row.PayloadHash);
    }

    [Fact]
    public async Task The_relay_sends_the_stored_ciphertext_unchanged_and_the_consumer_hands_the_handler_the_plaintext_message()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var sink = await shop.ListenAsync("orders");
        var order = Order();
        await shop.StageAsync(order);
        var stored = await OnlyOutboxRowAsync(shop);
        await shop.InnerStore.ReleaseOutboxAsync([stored.MessageId], 99, "probe", Ct);

        await shop.CreateRelay().RunOnceAsync(Ct);
        var delivered = await sink.NextAsync();

        Assert.Equal(stored.Payload, delivered.Payload.ToArray());
        Assert.Equal(-1, delivered.Payload.Span.IndexOf("SKU-SECRET-1"u8));

        var handled = new List<OrderPlaced>();
        var decision = await Consumer(shop, handled).OnMessageAsync(delivered, Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(order, Assert.Single(handled));
    }

    [Fact]
    public async Task A_tampered_message_is_rejected_as_DecryptFailed_and_the_handler_never_runs()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var message = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var altered = message.Payload.ToArray();
        altered[20] ^= 1;
        var handled = new List<OrderPlaced>();

        var decision = await Consumer(shop, handled).OnMessageAsync(Envelope(message.Header, altered), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.DecryptFailed, decision.Reason);
        Assert.Empty(handled);
    }

    [Fact]
    public async Task A_message_with_an_unknown_key_is_rejected_as_UnknownKey()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k2));
        var sender = new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(_k1) });
        var message = await sender.SerializeAsync(Order(), ct: Ct);
        var handled = new List<OrderPlaced>();

        var decision = await Consumer(shop, handled).OnMessageAsync(Envelope(message.Header, message.Payload.ToArray()), Ct);

        Assert.Equal(RejectReason.UnknownKey, decision.Reason);
        Assert.Empty(handled);
    }

    [Fact]
    public async Task A_ciphertext_replayed_under_another_message_id_is_rejected()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var victim = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var other = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var handled = new List<OrderPlaced>();

        var decision = await Consumer(shop, handled).OnMessageAsync(Envelope(other.Header, victim.Payload.ToArray()), Ct);

        Assert.Equal(RejectReason.DecryptFailed, decision.Reason);
        Assert.Empty(handled);
    }

    [Fact]
    public async Task A_plaintext_message_for_an_encrypted_contract_is_rejected_as_EncryptionRequired()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var plainContracts = new ContractRegistryBuilder()
            .Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, "orders")
            .Build();
        var plain = new MessageSerializer(plainContracts, shop.Time, new MessageSerializerOptions { ServiceName = "orders" }).Serialize(Order());
        var handled = new List<OrderPlaced>();

        var decision = await Consumer(shop, handled).OnMessageAsync(Envelope(plain.Header, plain.Payload.ToArray()), Ct);

        Assert.Equal(RejectReason.EncryptionRequired, decision.Reason);
        Assert.Empty(handled);
    }

    [Fact]
    public async Task A_key_provider_outage_is_not_a_rejection_the_exception_reaches_the_transport_for_redelivery()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new RecordingKeyProvider(new StaticMessageKeyProvider(_k1)) { Failure = new TimeoutException("vault down") });
        var message = await new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(_k1) })
            .SerializeAsync(Order(), ct: Ct);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await Consumer(shop, []).OnMessageAsync(Envelope(message.Header, message.Payload.ToArray()), Ct));
    }

    [Fact]
    public async Task A_redelivered_ciphertext_is_a_duplicate_and_the_handler_runs_once()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var message = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var handled = new List<OrderPlaced>();
        var consumer = Consumer(shop, handled);

        var first = await consumer.OnMessageAsync(Envelope(message.Header, message.Payload.ToArray(), 1), Ct);
        var second = await consumer.OnMessageAsync(Envelope(message.Header, message.Payload.ToArray(), 2), Ct);

        Assert.Equal(SettlementKind.Complete, first.Kind);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Single(handled);
    }

    [Fact]
    public async Task The_same_message_id_encrypted_twice_is_an_IdConflict_because_the_ciphertext_differs()
    {
        // The documented cost of hashing ciphertext: a producer that re-serializes a message under a fixed id gets a new
        // nonce, so the consumer sees different bytes under one id. Stage once and resend the stored bytes.
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var options = new StageOptions { MessageId = Guid.NewGuid().ToString("D") };
        var order = Order();
        var first = await shop.Serializer.SerializeAsync(order, options, Ct);
        var second = await shop.Serializer.SerializeAsync(order, options, Ct);
        var handled = new List<OrderPlaced>();
        var consumer = Consumer(shop, handled);

        await consumer.OnMessageAsync(Envelope(first.Header, first.Payload.ToArray()), Ct);
        var decision = await consumer.OnMessageAsync(Envelope(second.Header, second.Payload.ToArray()), Ct);

        Assert.Equal(RejectReason.IdConflict, decision.Reason);
        Assert.Single(handled);
    }

    [Fact]
    public async Task After_rotation_in_flight_messages_under_the_old_key_are_still_handled()
    {
        await using var oldShop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var inFlight = await oldShop.Serializer.SerializeAsync(Order(), ct: Ct);

        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k2, [_k1]));
        var fresh = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var handled = new List<OrderPlaced>();
        var consumer = Consumer(shop, handled);

        await consumer.OnMessageAsync(Envelope(inFlight.Header, inFlight.Payload.ToArray()), Ct);
        await consumer.OnMessageAsync(Envelope(fresh.Header, fresh.Payload.ToArray()), Ct);

        Assert.Equal(2, handled.Count);
        Assert.Equal("k1", inFlight.Header.Encryption!.KeyId);
        Assert.Equal("k2", fresh.Header.Encryption!.KeyId);
    }

    [Fact]
    public async Task Logs_hold_neither_plaintext_nor_key_material_for_success_tamper_unknown_key_and_wrong_key()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_k1));
        var logger = new CapturingLogger<MessageConsumer>();
        var consumer = Consumer(shop, [], logger);
        var good = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var tamperedMessage = await shop.Serializer.SerializeAsync(Order(), ct: Ct);
        var tampered = tamperedMessage.Payload.ToArray();
        tampered[^1] ^= 1;
        var unknown = await new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(_k2) })
            .SerializeAsync(Order(), ct: Ct);
        var wrongKey = await new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(MessageKey.Generate("k1")) })
            .SerializeAsync(Order(), ct: Ct);

        await consumer.OnMessageAsync(Envelope(good.Header, good.Payload.ToArray()), Ct);
        await consumer.OnMessageAsync(Envelope(tamperedMessage.Header, tampered), Ct);
        await consumer.OnMessageAsync(Envelope(unknown.Header, unknown.Payload.ToArray()), Ct);
        await consumer.OnMessageAsync(Envelope(wrongKey.Header, wrongKey.Payload.ToArray()), Ct);

        Assert.NotEmpty(logger.Lines);
        var everything = string.Join('\n', logger.Lines);
        Assert.DoesNotContain("SKU-SECRET-1", everything, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(_k1.Material.Span), everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(_k1.Material.Span), everything, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(tampered), everything, StringComparison.Ordinal);
        Assert.Contains(RejectReason.DecryptFailed, everything, StringComparison.Ordinal);
        Assert.Contains(RejectReason.UnknownKey, everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_exceptions_do_not_leak_into_the_staging_exception_text_beyond_the_provider_message()
    {
        await using var shop = new ShopHarness(contracts: Registry(), keys: new RecordingKeyProvider(new StaticMessageKeyProvider(_k1)) { Failure = new TimeoutException("vault down") });

        var ex = await Assert.ThrowsAsync<TimeoutException>(async () => await shop.StageAsync(Order()));

        Assert.DoesNotContain("SKU-SECRET-1", ex.ToString(), StringComparison.Ordinal);
        Assert.Empty(await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct));
    }
}
