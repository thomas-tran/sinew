using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.Tests.Security;

/// <summary>
/// Release gate 3: no payload plaintext and no key material in logs, spans, metric tags or quarantine listings, on the success path and
/// on every failure path of an encrypted message. A test cannot prove the absence of every leak; it runs each path that logs, traces or
/// parks a message and searches everything the providers received, including exception text and stack traces.
/// </summary>
public class NoSecretsInTelemetryTests
{
    private const string Secret = "SKU-SECRET-7f3a91";
    private const string BusinessKeyValue = "BK-7f3a91";

    // A different marker for the tests whose handler quotes the payload in its exception. Span capture is process-wide, so one test
    // that puts its marker into a span would otherwise show up in the "no leak" assertions of a test running beside it.
    private const string Quoted = "SKU-QUOTED-5c2e08";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MessageKey _key = MessageKey.Generate("k1");

    private static ContractRegistry Registry() => new ContractRegistryBuilder()
        .Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, "orders", orderingKey: m => m.OrderId.ToString(), encrypt: true)
        .Add(Contracts.ReserveStockName, 1, ShopJsonContext.Default.ReserveStock, "inventory")
        .Build();

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static IncomingEnvelope Envelope(SerializedMessage message, byte[]? payload = null, int deliveryCount = 1) => new()
    {
        Headers = CloudEventsHeaders.Write(message.Header),
        Payload = payload ?? message.Payload,
        DeliveryCount = deliveryCount,
        Received = new StubReceived(),
    };

    // Reports each delivery the consumer finished, so the test waits for the broker path instead of sleeping.
    private sealed class SignallingSink(IMessageSink inner) : IMessageSink
    {
        private readonly Channel<bool> _done = Channel.CreateUnbounded<bool>();

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            _done.Writer.TryWrite(true);
            return decision;
        }

        public async Task NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _done.Reader.ReadAsync(guard.Token);
        }
    }

    private sealed record Run(ShopHarness Shop, LogCapture Logs, ActivityCapture Spans, MessageConsumer Consumer, QuarantineService Quarantine, byte[] Ciphertext);

    // Exercises the broker path (a failed send, a resend, a delivery) and then each way a consumer can refuse or fail a message.
    private static async Task<Run> RunEverythingAsync(LogCapture logs, ActivityCapture spans, ShopHarness shop)
    {
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var consumer = new MessageConsumer(
            shop.Store, shop.Serializer, shop.Stager, shop.Time,
            new MessageConsumerOptions { Name = "inventory", QuarantineRejected = true, MaxDeliveryAttempts = 2 },
            shop.Meters, loggers.CreateLogger<MessageConsumer>())
            .Handle<OrderPlaced>((m, _, _) => m.Quantity == 99 ? throw new InvalidOperationException("the handler failed") : default);

        // Broker path: the first send fails, the relay backs off and sends again, and the consumer handles the delivery.
        var sink = new SignallingSink(consumer);
        await using var receiver = await shop.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = "orders", MaxInFlight = 1 }, sink, Ct);
        await receiver.StartAsync(Ct);
        await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1), new StageOptions { Tenant = "seller-42", BusinessKey = new BusinessKey("OrderNumber", BusinessKeyValue) });
        shop.Transport.BeforeSend = _ => new System.IO.IOException("broker down");
        using var relay = new OutboxRelay(
            shop.Store, shop.Transport, shop.Time,
            new RelayOptions { Instance = "relay-a", Jitter = () => 1.0 }, shop.Meters, loggers.CreateLogger<OutboxRelay>());
        await relay.RunOnceAsync(Ct);
        shop.Transport.BeforeSend = null;
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        await relay.RunOnceAsync(Ct);
        await sink.NextAsync();

        // A store failure on the relay's mark, so the relay logs a failed cycle with a store exception.
        shop.Store.CrashOnNextMark = true;
        await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1));
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.RunOnceAsync(Ct));
        await sink.NextAsync();

        // Consumer paths: handler failure (retry, then reject and park), tamper, wrong key, no handler, plaintext for an encrypted contract.
        var failing = await shop.Serializer.SerializeAsync(new OrderPlaced(Guid.NewGuid(), Secret, 99), new StageOptions { BusinessKey = new BusinessKey("OrderNumber", BusinessKeyValue) }, Ct);
        await consumer.OnMessageAsync(Envelope(failing), Ct);
        await consumer.OnMessageAsync(Envelope(failing, deliveryCount: 2), Ct);

        var tampered = await shop.Serializer.SerializeAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1), ct: Ct);
        var tamperedPayload = (byte[])tampered.Payload.Clone();
        tamperedPayload[^1] ^= 1;
        await consumer.OnMessageAsync(Envelope(tampered, tamperedPayload), Ct);

        var wrongKey = await new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(MessageKey.Generate("k1")) })
            .SerializeAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1), ct: Ct);
        await consumer.OnMessageAsync(Envelope(wrongKey), Ct);

        var unknownKey = await new MessageSerializer(Registry(), shop.Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = new StaticMessageKeyProvider(MessageKey.Generate("k-unknown")) })
            .SerializeAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1), ct: Ct);
        await consumer.OnMessageAsync(Envelope(unknownKey), Ct);

        var noHandler = await shop.Serializer.SerializeAsync(new ReserveStock(Guid.NewGuid(), Secret, 1), ct: Ct);
        await consumer.OnMessageAsync(Envelope(noHandler), Ct);

        var plaintext = await new MessageSerializer(
                new ContractRegistryBuilder().Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, "orders").Build(),
                shop.Time, new MessageSerializerOptions { ServiceName = "orders" })
            .SerializeAsync(new OrderPlaced(Guid.NewGuid(), Secret, 1), ct: Ct);
        await consumer.OnMessageAsync(Envelope(plaintext), Ct);

        var quarantine = new QuarantineService(shop.Store, name => name == "inventory" ? consumer : null, new MessagingTelemetry(shop.Meters));
        return new Run(shop, logs, spans, consumer, quarantine, failing.Payload);
    }

    [Fact]
    public async Task Logs_spans_and_metric_tags_hold_no_payload_plaintext_and_no_key_material_on_any_path_of_an_encrypted_message()
    {
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));

        await RunEverythingAsync(logs, spans, shop);

        // Guard against a test that passes because nothing was captured.
        Assert.NotEmpty(logs.Lines);
        Assert.Contains(spans.Spans, span => span.Contains("process", StringComparison.Ordinal));
        Assert.NotEmpty(shop.Measure.AllTags());

        var keyHex = Convert.ToHexString(_key.Material.Span);
        var keyBase64 = Convert.ToBase64String(_key.Material.Span);
        foreach (var (channel, text) in new[] { ("logs", logs.Everything), ("spans", spans.Everything), ("metric tags", string.Join('\n', shop.Measure.AllTags())) })
        {
            Assert.False(text.Contains(Secret, StringComparison.Ordinal), $"The payload plaintext appears in the {channel}.");
            Assert.False(text.Contains(keyHex, StringComparison.OrdinalIgnoreCase), $"The key (hex) appears in the {channel}.");
            Assert.False(text.Contains(keyBase64, StringComparison.Ordinal), $"The key (base64) appears in the {channel}.");
        }
    }

    [Fact]
    public async Task The_business_key_value_is_in_spans_as_documented_and_never_in_logs_or_metric_tags()
    {
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));

        await RunEverythingAsync(logs, spans, shop);

        Assert.Contains(BusinessKeyValue, spans.Everything, StringComparison.Ordinal);
        Assert.DoesNotContain(BusinessKeyValue, logs.Everything, StringComparison.Ordinal);
        Assert.DoesNotContain(BusinessKeyValue, string.Join('\n', shop.Measure.AllTags()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metric_tags_never_carry_a_message_id_or_an_ordering_or_business_key()
    {
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));
        var orderId = Guid.NewGuid();
        var messageId = await shop.StageAsync(new OrderPlaced(orderId, Secret, 1), new StageOptions { CorrelationId = "corr-7f3a91" });

        await RunEverythingAsync(logs, spans, shop);

        var tags = string.Join('\n', shop.Measure.AllTags());
        Assert.DoesNotContain(messageId, tags, StringComparison.Ordinal);
        Assert.DoesNotContain(orderId.ToString(), tags, StringComparison.Ordinal);
        Assert.DoesNotContain("corr-7f3a91", tags, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quarantine_listing_keeps_an_encrypted_body_encrypted_and_its_text_fields_hold_no_plaintext()
    {
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));
        var run = await RunEverythingAsync(logs, spans, shop);

        var listed = await run.Quarantine.ListAsync(new QuarantineQuery(), Ct);

        Assert.True(listed.Count >= 5, "The failure paths should have parked their messages.");
        var parkedFailing = Assert.Single(listed, record => record.Entry.Reason == RejectReason.RetriesExhausted);
        Assert.Equal(run.Ciphertext, parkedFailing.Entry.Payload);
        // Quarantine keeps the bytes as they arrived. A message that was sent in plaintext (a contract that is not encrypted, or a producer
        // that skipped encryption) is parked in plaintext; the guarantee is that Sinew never decrypts what it parks.
        string[] plaintextOnTheWire = [RejectReason.NoHandler, RejectReason.EncryptionRequired];
        foreach (var record in listed)
        {
            var entry = record.Entry;
            var secret = Encoding.UTF8.GetBytes(Secret);
            if (!plaintextOnTheWire.Contains(entry.Reason))
            {
                Assert.Equal(-1, entry.Payload.AsSpan().IndexOf(secret));
            }

            Assert.Equal(-1, entry.Envelope.AsSpan().IndexOf(secret));
            Assert.DoesNotContain(Secret, entry.Reason + " " + entry.Description + " " + record.ResolutionNote, StringComparison.Ordinal);
        }

        Assert.Contains(listed, record => record.Entry.Reason == RejectReason.DecryptFailed);
    }

    [Fact]
    public async Task The_failure_detail_sent_to_the_broker_names_the_exception_type_and_never_its_message()
    {
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory", MaxDeliveryAttempts = 1 }, shop.Meters)
            .Handle<OrderPlaced>((m, _, _) => throw new InvalidOperationException("could not reserve " + m.Sku));
        var message = await shop.Serializer.SerializeAsync(new OrderPlaced(Guid.NewGuid(), Quoted, 1), ct: Ct);

        var decision = await consumer.OnMessageAsync(Envelope(message), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.DoesNotContain(Quoted, decision.Description ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(Quoted, string.Join(' ', decision.Properties!.Values), StringComparison.Ordinal);
        Assert.Equal(typeof(InvalidOperationException).FullName, decision.Properties!["exception.type"]);
    }

    [Fact]
    public async Task A_handler_exception_is_logged_and_traced_as_the_handler_wrote_it_so_the_handler_owns_what_its_message_says()
    {
        // The limit the docs state: Sinew keeps the exception text out of the broker's record but logs and traces the exception itself.
        using var logs = new LogCapture();
        using var spans = new ActivityCapture();
        await using var shop = new ShopHarness(contracts: Registry(), keys: new StaticMessageKeyProvider(_key));
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory" }, shop.Meters, loggers.CreateLogger<MessageConsumer>())
            .Handle<OrderPlaced>((m, _, _) => throw new InvalidOperationException("could not reserve " + m.Sku));
        var message = await shop.Serializer.SerializeAsync(new OrderPlaced(Guid.NewGuid(), Quoted, 1), ct: Ct);

        await consumer.OnMessageAsync(Envelope(message), Ct);

        Assert.Contains(Quoted, logs.Everything, StringComparison.Ordinal);
        Assert.Contains(Quoted, spans.Everything, StringComparison.Ordinal);
    }
}
