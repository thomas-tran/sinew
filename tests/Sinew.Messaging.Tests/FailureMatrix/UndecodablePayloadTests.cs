using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>A code whose converter throws an exception type no codec is documented to throw, as application converters do.</summary>
public sealed class StrictCodeConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString() is "known" ? "known" : throw new KeyNotFoundException("no such code");

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public sealed record Coded([property: JsonConverter(typeof(StrictCodeConverter))] string Code);

[JsonSerializable(typeof(Coded))]
internal sealed partial class CodedJsonContext : JsonSerializerContext
{
}

/// <summary>A payload the codec cannot read is refused, whatever the codec throws.</summary>
public class UndecodablePayloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Unreadable = "{\"Code\":\"unknown\"}"u8.ToArray();

    [Fact]
    public async Task Any_exception_of_the_codec_refuses_the_message()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, out var handled, out var serializer);

        var decision = await consumer.OnMessageAsync(Envelope(serializer, Unreadable), Ct);

        Assert.Equal((SettlementKind.Reject, RejectReason.DecodeFailed), (decision.Kind, decision.Reason));
        Assert.Empty(handled);
    }

    [Fact]
    public async Task One_unreadable_message_does_not_stop_the_rest_of_its_batch()
    {
        await using var shop = new ShopHarness();
        var serializer = Serializer(shop);
        var handled = 0;
        var consumer = new MessageConsumer(shop.Store, serializer, new MessageStager(serializer), shop.Time, new MessageConsumerOptions { Name = "codes" }, shop.Meters)
            .HandleBatch<Coded>((batch, _) =>
            {
                handled += batch.Count;
                return default;
            });

        var decisions = await consumer.OnBatchAsync([Envelope(serializer), Envelope(serializer, Unreadable), Envelope(serializer)], Ct);

        Assert.Equal(2, handled);
        Assert.Equal([SettlementKind.Complete, SettlementKind.Reject, SettlementKind.Complete], [decisions[0].Kind, decisions[1].Kind, decisions[2].Kind]);
    }

    private static MessageConsumer Consumer(ShopHarness shop, out List<Coded> handled, out MessageSerializer serializer)
    {
        serializer = Serializer(shop);
        var seen = handled = [];
        return new MessageConsumer(
            shop.Store, serializer, new MessageStager(serializer), shop.Time, new MessageConsumerOptions { Name = "codes" }, shop.Meters)
            .Handle<Coded>((m, _, _) =>
            {
                seen.Add(m);
                return default;
            });
    }

    private static MessageSerializer Serializer(ShopHarness shop) =>
        new(new ContractRegistryBuilder().Add("tests.coded", 1, CodedJsonContext.Default.Coded, "codes").Build(), shop.Time);

    private static IncomingEnvelope Envelope(MessageSerializer serializer, byte[]? payload = null)
    {
        var message = serializer.Serialize(new Coded("known"));
        return new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(message.Header),
            Payload = payload ?? message.Payload.ToArray(),
            DeliveryCount = 1,
            Received = new StubReceived(),
        };
    }

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}
