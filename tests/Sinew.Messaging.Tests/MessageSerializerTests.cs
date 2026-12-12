using System;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests;

public partial class MessageSerializerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Start);

    private MessageSerializer Create(ContractRegistry? contracts = null, MessageSerializerOptions? options = null) =>
        new(contracts ?? Contracts.Shop(), _time, options ?? new MessageSerializerOptions { ServiceName = "orders" });

    [Fact]
    public void Serialize_assigns_a_version_7_id_whose_timestamp_comes_from_the_time_provider()
    {
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        Span<byte> bytes = stackalloc byte[16];
        Assert.True(Guid.ParseExact(message.Header.Id, "D").TryWriteBytes(bytes, bigEndian: true, out _));
        Assert.Equal(7, bytes[6] >> 4);
        var milliseconds = ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24) | ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5];
        Assert.Equal(Start.ToUnixTimeMilliseconds(), milliseconds);
    }

    [Fact]
    public void Serialize_fills_the_envelope_from_the_registered_contract()
    {
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        var header = message.Header;
        Assert.Equal("/services/orders", header.Source);
        Assert.Equal(new ContractKey(Contracts.OrderPlacedName, 1), header.Contract);
        Assert.Equal("application/json", header.ContentType);
        Assert.Equal(Start, header.Time);
        Assert.Equal("orders", message.Destination);
        Assert.Equal(Samples.OrderId.ToString(), header.OrderingKey);
    }

    [Fact]
    public void Serialize_truncates_time_to_whole_milliseconds()
    {
        _time.SetUtcNow(Start.AddTicks(4321));

        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        Assert.Equal(Start, message.Header.Time);
    }

    [Fact]
    public void Serialize_starts_a_new_flow_when_no_correlation_is_given()
    {
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        Assert.Equal(message.Header.Id, message.Header.CorrelationId);
        Assert.Null(message.Header.CausationId);
    }

    [Fact]
    public void Serialize_carries_the_caller_supplied_context()
    {
        var correlation = Guid.NewGuid().ToString("D");
        var causation = Guid.NewGuid().ToString("D");

        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2), new StageOptions
        {
            CorrelationId = correlation,
            CausationId = causation,
            Tenant = "seller-42",
            OriginSubject = "c-8a1f",
            OrderingKey = "custom",
            Subject = "orders.au",
            ExpiresIn = TimeSpan.FromMinutes(5),
            Headers = new System.Collections.Generic.Dictionary<string, string> { ["x-channel"] = "web" },
        });

        var header = message.Header;
        Assert.Equal(correlation, header.CorrelationId);
        Assert.Equal(causation, header.CausationId);
        Assert.Equal("seller-42", header.Tenant);
        Assert.Equal("c-8a1f", header.OriginSubject);
        Assert.Equal("custom", header.OrderingKey);
        Assert.Equal("orders.au", header.Subject);
        Assert.Equal(Start.AddMinutes(5), header.ExpiresAt);
        Assert.Equal("web", header.Headers["x-channel"]);
    }

    [Fact]
    public void Serialize_expiry_counts_from_the_due_time_not_the_staging_time()
    {
        var due = Start.AddHours(1);

        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2), new StageOptions
        {
            DeliverAt = due,
            ExpiresIn = TimeSpan.FromMinutes(5),
        });

        Assert.Equal(due, message.DueAt);
        Assert.Equal(due.AddMinutes(5), message.Header.ExpiresAt);
    }

    [Fact]
    public void Serialize_without_a_delivery_time_is_due_at_staging_time()
    {
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        Assert.Equal(Start, message.DueAt);
    }

    [Fact]
    public void Serialize_produces_the_json_payload_and_its_hash_once()
    {
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        var expected = JsonSerializer.SerializeToUtf8Bytes(new OrderPlaced(Samples.OrderId, "SKU-1", 2), ShopJsonContext.Default.OrderPlaced);
        Assert.Equal(expected, message.Payload);
        Assert.Equal(PayloadHash.Compute(expected), message.PayloadHash);
        Assert.Equal(16, message.PayloadHash.Length);
    }

    [Fact]
    public void Serialize_when_the_type_has_no_registered_contract_throws_and_says_how_to_fix_it()
    {
        var serializer = Create();

        var error = Assert.Throws<InvalidOperationException>(() => serializer.Serialize(new Uri("http://example.test")));

        Assert.Contains("System.Uri", error.Message, StringComparison.Ordinal);
        Assert.Contains("ContractRegistryBuilder", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_returns_the_message_that_was_serialized()
    {
        var serializer = Create();
        var original = new OrderPlaced(Samples.OrderId, "SKU-1", 2);
        var message = serializer.Serialize(original);

        var result = serializer.Deserialize(message.Header, message.Payload);

        Assert.True(result.IsSuccess);
        Assert.Equal(original, result.Message);
    }

    [Fact]
    public void Deserialize_when_the_contract_is_not_allowlisted_rejects_it_without_parsing_the_payload()
    {
        var serializer = Create();
        var header = Samples.MinimalHeader() with { Contract = new ContractKey("unknown.thing", 1) };

        var result = serializer.Deserialize(header, Encoding.UTF8.GetBytes("this is not json"));

        Assert.False(result.IsSuccess);
        Assert.Equal(RejectReason.UnknownContract, result.Reason);
    }

    [Fact]
    public void Deserialize_does_not_repeat_an_unknown_contract_name_that_holds_a_line_break()
    {
        var serializer = Create();
        var header = Samples.MinimalHeader() with { Contract = new ContractKey("unknown\r\nforged log line", 1) };

        var result = serializer.Deserialize(header, "{}"u8.ToArray());

        Assert.Equal(RejectReason.UnknownContract, result.Reason);
        Assert.DoesNotContain("forged", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_when_the_version_is_not_allowlisted_rejects_it()
    {
        var serializer = Create();
        var header = Samples.MinimalHeader() with { Contract = new ContractKey(Contracts.OrderPlacedName, 2) };

        var result = serializer.Deserialize(header, "{}"u8.ToArray());

        Assert.Equal(RejectReason.UnknownContract, result.Reason);
    }

    [Fact]
    public void Deserialize_when_the_producer_sent_no_version_and_one_is_allowlisted_uses_it()
    {
        var serializer = Create();
        var message = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));
        var header = message.Header with { Contract = new ContractKey(Contracts.OrderPlacedName, 0) };

        var result = serializer.Deserialize(header, message.Payload);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void Deserialize_when_the_producer_sent_no_version_and_several_are_allowlisted_rejects_it()
    {
        var contracts = Contracts.ShopBuilder()
            .Add(Contracts.OrderPlacedName, 2, ShopJsonContext.Default.OrderPlacedV2, destination: "orders")
            .Build();
        var serializer = Create(contracts);
        var header = Samples.MinimalHeader() with { Contract = new ContractKey(Contracts.OrderPlacedName, 0) };

        var result = serializer.Deserialize(header, "{}"u8.ToArray());

        Assert.Equal(RejectReason.UnknownContract, result.Reason);
    }

    [Fact]
    public void Deserialize_when_the_content_type_has_no_codec_rejects_it()
    {
        var serializer = Create();
        var message = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));
        var header = message.Header with { ContentType = "application/x-protobuf" };

        var result = serializer.Deserialize(header, message.Payload);

        Assert.Equal(RejectReason.UnsupportedContentType, result.Reason);
    }

    [Fact]
    public void Deserialize_when_the_payload_is_larger_than_the_limit_rejects_it_before_decoding()
    {
        var serializer = Create(options: new MessageSerializerOptions { ServiceName = "orders", MaxPayloadBytes = 8 });
        var message = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));

        var result = serializer.Deserialize(message.Header, message.Payload);

        Assert.Equal(RejectReason.Oversize, result.Reason);
    }

    [Fact]
    public void Deserialize_when_the_message_has_expired_rejects_it()
    {
        var serializer = Create();
        var message = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2), new StageOptions { ExpiresIn = TimeSpan.FromMinutes(1) });
        _time.Advance(TimeSpan.FromMinutes(1));

        var result = serializer.Deserialize(message.Header, message.Payload);

        Assert.Equal(RejectReason.Expired, result.Reason);
    }

    [Fact]
    public void Deserialize_when_the_payload_cannot_be_decoded_rejects_it()
    {
        var serializer = Create();
        var header = Create().Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2)).Header;

        var result = serializer.Deserialize(header, Encoding.UTF8.GetBytes("{\"OrderId\": \"not a guid\"}"));

        Assert.Equal(RejectReason.DecodeFailed, result.Reason);
    }

    private sealed record Probe(string Value);

    private sealed class FailingCodec(Exception failure) : IContractCodec<Probe>
    {
        public string ContentType => "application/json";

        public void Encode(Probe message, System.Buffers.IBufferWriter<byte> output) => BuffersExtensions.Write(output, "{}"u8);

        public Probe Decode(System.Buffers.ReadOnlySequence<byte> payload) => throw failure;
    }

    public static TheoryData<Exception> DecodeFailures => new()
    {
        new ArgumentException("rejected by a validating constructor"),
        new ArgumentOutOfRangeException("quantity"),
        new FormatException("a custom converter could not parse the value"),
        new OverflowException("a custom converter overflowed"),
    };

    [Theory]
    [MemberData(nameof(DecodeFailures))]
    public void Deserialize_when_the_codec_rejects_the_payload_with_any_value_exception_returns_DecodeFailed(Exception failure)
    {
        var serializer = Create(new ContractRegistryBuilder().Add("probe.checked", 1, new FailingCodec(failure), destination: "probe").Build());
        var header = serializer.Serialize(new Probe("x")).Header;

        var result = serializer.Deserialize(header, "{}"u8.ToArray());

        Assert.Equal(RejectReason.DecodeFailed, result.Reason);
    }

    [Fact]
    public void Deserialize_when_bytes_follow_the_json_value_rejects_it()
    {
        var serializer = Create();
        var message = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));
        var payload = message.Payload.ToArray().Concat(Encoding.UTF8.GetBytes("{\"OrderId\":\"" + Guid.Empty + "\",\"Sku\":\"x\",\"Quantity\":1}")).ToArray();

        var result = serializer.Deserialize(message.Header, payload);

        Assert.Equal(RejectReason.DecodeFailed, result.Reason);
    }

    [Fact]
    public void Deserialize_accepts_whitespace_after_the_json_value()
    {
        var serializer = Create();
        var message = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2));
        var payload = message.Payload.ToArray().Concat(" \r\n"u8.ToArray()).ToArray();

        var result = serializer.Deserialize(message.Header, payload);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void Deserialize_applies_the_reader_options_of_the_json_context()
    {
        var lenient = new ContractRegistryBuilder().Add(Contracts.OrderPlacedName, 1, LenientJsonContext.Default.OrderPlaced, destination: "orders").Build();
        var serializer = Create(lenient);
        var header = serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2)).Header;
        var payload = Encoding.UTF8.GetBytes("{\"OrderId\":\"" + Samples.OrderId + "\",\"Sku\":\"x\",\"Quantity\":1,}");

        Assert.True(serializer.Deserialize(header, payload).IsSuccess);
        Assert.Equal(RejectReason.DecodeFailed, Create().Deserialize(header, payload).Reason);
    }

    [System.Text.Json.Serialization.JsonSourceGenerationOptions(AllowTrailingCommas = true)]
    [System.Text.Json.Serialization.JsonSerializable(typeof(OrderPlaced))]
    private sealed partial class LenientJsonContext : System.Text.Json.Serialization.JsonSerializerContext
    {
    }

    [Fact]
    public void ContractRegistryBuilder_when_the_same_wire_name_and_version_is_added_twice_throws()
    {
        var builder = Contracts.ShopBuilder();

        var error = Assert.Throws<InvalidOperationException>(() =>
            builder.Add(Contracts.OrderPlacedName, 1, ShopJsonContext.Default.ReserveStock, destination: "x"));

        Assert.Contains(Contracts.OrderPlacedName, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ContractRegistryBuilder_when_the_same_type_is_added_twice_throws()
    {
        var builder = Contracts.ShopBuilder();

        Assert.Throws<InvalidOperationException>(() =>
            builder.Add("orders.order-placed-again", 1, ShopJsonContext.Default.OrderPlaced, destination: "x"));
    }

    [Fact]
    public void Serialize_is_repeatable_per_message_with_distinct_ids()
    {
        var serializer = Create();

        var ids = Enumerable.Range(0, 50)
            .Select(_ => serializer.Serialize(new OrderPlaced(Samples.OrderId, "SKU-1", 2)).Header.Id)
            .ToHashSet();

        Assert.Equal(50, ids.Count);
    }
}
