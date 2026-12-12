using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests;

// SG-01 and SG-02: message, correlation and causation IDs are opaque strings from staging to the consumer.
public class StringIdentityTests
{
    private const string BusinessId = "ORD-2026/12#05:ä-1";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    private MessageSerializer Serializer() =>
        new(Contracts.Shop(), _time, new MessageSerializerOptions { ServiceName = "orders" });

    private static OrderPlaced Order() => new(Samples.OrderId, "SKU-1", 2);

    [Fact]
    public void Serialize_keeps_a_caller_chosen_string_id_unchanged()
    {
        var message = Serializer().Serialize(Order(), new StageOptions { MessageId = BusinessId });

        Assert.Equal(BusinessId, message.Header.Id);
        Assert.Equal(BusinessId, message.Header.CorrelationId);
    }

    [Fact]
    public void Serialize_generates_a_version_7_guid_text_when_no_id_is_given()
    {
        var message = Serializer().Serialize(Order());

        Assert.True(Guid.TryParseExact(message.Header.Id, "D", out var id));
        Assert.Equal(7, id.Version);
    }

    [Fact]
    public void Serialize_carries_string_correlation_and_causation_ids()
    {
        var message = Serializer().Serialize(Order(), new StageOptions { CorrelationId = "case 4711", CausationId = "req/9" });

        Assert.Equal("case 4711", message.Header.CorrelationId);
        Assert.Equal("req/9", message.Header.CausationId);
    }

    [Theory]
    [InlineData(129)]
    [InlineData(200)]
    public void Serialize_refuses_a_tenant_longer_than_the_id_limit(int length)
    {
        var ex = Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { Tenant = new string('t', length) }));

        Assert.Equal("Tenant", ex.ParamName);
    }

    [Theory]
    [InlineData("seller\0-42")]
    [InlineData("")]
    public void Serialize_refuses_an_empty_tenant_or_one_with_a_control_character(string tenant)
    {
        Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { Tenant = tenant }));
    }

    [Fact]
    public void Serialize_refuses_an_ordering_key_or_subject_with_a_control_character()
    {
        Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { OrderingKey = "k\0" }));
        Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { Subject = "orders\n.au" }));
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void Serialize_accepts_an_id_up_to_the_limit_and_refuses_a_longer_one(int length, bool accepted)
    {
        var id = new string('a', length);
        var options = new StageOptions { MessageId = id };

        if (accepted)
        {
            Assert.Equal(id, Serializer().Serialize(Order(), options).Header.Id);
            return;
        }

        var ex = Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), options));
        Assert.Contains("128", ex.Message, StringComparison.Ordinal);
        Assert.Contains("message ID", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(id, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_refuses_a_too_long_correlation_or_causation_id_and_names_which()
    {
        var tooLong = new string('c', EnvelopeFormat.MaxIdLength + 1);

        var correlation = Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { CorrelationId = tooLong }));
        var causation = Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { CausationId = tooLong }));

        Assert.Contains("correlation ID", correlation.Message, StringComparison.Ordinal);
        Assert.Contains("causation ID", causation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has\nnewline")]
    [InlineData("has\0nul")]
    public void Serialize_refuses_an_empty_id_or_one_with_control_characters(string id)
    {
        Assert.Throws<ArgumentException>(() => Serializer().Serialize(Order(), new StageOptions { MessageId = id }));
    }

    [Fact]
    public void EnvelopeFormat_round_trips_string_ids()
    {
        var header = Samples.MinimalHeader() with { Id = BusinessId, CorrelationId = "case 4711", CausationId = "req/9" };

        var ok = EnvelopeFormat.TryRead(EnvelopeFormat.Write(header), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, parsed);
    }

    [Fact]
    public void CloudEventsHeaders_round_trips_string_ids()
    {
        var header = Samples.MinimalHeader() with { Id = BusinessId, CorrelationId = "case 4711", CausationId = "req/9" };

        var ok = CloudEventsHeaders.TryRead(CloudEventsHeaders.Write(header), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, parsed);
    }

    [Theory]
    [InlineData("id", "")]
    [InlineData("id", "bad\tid")]
    [InlineData("correlationid", "bad\nid")]
    public void TryRead_refuses_an_empty_id_or_one_with_control_characters(string attribute, string value)
    {
        var json = Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.FullHeader()));
        var replaced = ReplaceAttribute(json, attribute, value);

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(replaced), out _, out var error);

        Assert.False(ok);
        Assert.Contains(attribute, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_refuses_an_id_longer_than_the_limit_and_states_the_limit()
    {
        var json = ReplaceAttribute(Encoding.UTF8.GetString(EnvelopeFormat.Write(Samples.FullHeader())), "id", new string('x', 129));

        var ok = EnvelopeFormat.TryRead(Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(ok);
        Assert.Contains("128", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_string_id_reaches_the_handler_unchanged_and_is_deduplicated_by_that_string()
    {
        await using var shop = new ShopHarness();
        var seen = new List<(string Id, string? Correlation)>();
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "inventory" }, shop.Meters)
            .Handle<OrderPlaced>((_, ctx, _) =>
            {
                seen.Add((ctx.Header.Id, ctx.Header.CorrelationId));
                return default;
            });
        var sink = await shop.ListenAsync("orders");

        await shop.StageAsync(Order(), new StageOptions { MessageId = BusinessId, CorrelationId = "case 4711" });
        using var relay = shop.CreateRelay();
        await relay.RunOnceAsync(CancellationToken.None);
        var delivered = await sink.NextAsync();
        Assert.Equal(SettlementKind.Complete, (await consumer.OnMessageAsync(delivered, CancellationToken.None)).Kind);
        Assert.Equal(SettlementKind.Complete, (await consumer.OnMessageAsync(delivered, CancellationToken.None)).Kind);

        Assert.Equal((BusinessId, (string?)"case 4711"), Assert.Single(seen));
    }

    [Fact]
    public async Task Staging_the_same_string_id_twice_in_one_tenant_is_refused_by_the_store()
    {
        await using var shop = new ShopHarness();
        await shop.StageAsync(Order(), new StageOptions { MessageId = BusinessId });

        await Assert.ThrowsAnyAsync<Exception>(() => shop.StageAsync(Order(), new StageOptions { MessageId = BusinessId }));
    }

    // Replaces one string attribute of the stored envelope, so the test can build an envelope that Write never produces.
    private static string ReplaceAttribute(string json, string attribute, string value)
    {
        using var doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name == attribute)
                {
                    writer.WriteString(attribute, value);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
