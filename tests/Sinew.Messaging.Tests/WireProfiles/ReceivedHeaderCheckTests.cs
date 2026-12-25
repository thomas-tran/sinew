using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests;

/// <summary>The consumer checks the values a wire profile read, so a profile that passes a sender's text through cannot bring a value Sinew would refuse to send.</summary>
public class ReceivedHeaderCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string TooLong = new('x', EnvelopeFormat.MaxIdLength + 1);

    public static TheoryData<string, EnvelopeHeader> Refused => new()
    {
        { "'id'", Header() with { Id = "a\0b" } },
        { "'id'", Header() with { Id = string.Empty } },
        { "'source'", Header() with { Source = "a\r\nb" } },
        { "'type'", Header() with { Contract = new ContractKey("a\nb", 1) } },
        { "'datacontenttype'", Header() with { ContentType = "a\nb" } },
        { "'subject'", Header() with { Subject = "a\nb" } },
        { "'correlationid'", Header() with { CorrelationId = TooLong } },
        { "'causationid'", Header() with { CausationId = "a\nb" } },
        { "'tenant'", Header() with { Tenant = "a\0b" } },
        { "'tenant'", Header() with { Tenant = TooLong } },
        { "'orderingkey'", Header() with { OrderingKey = "a\nb" } },
        { "'claimcheck'", Header() with { ClaimCheck = "a\nb" } },
        { "'originsub'", Header() with { OriginSubject = "a\nb" } },
        { "'businesskey'", Header() with { BusinessKey = new BusinessKey("OrderId", "a\u2028b") } },
        { "'tenant'", Header() with { Tenant = "a\u202Eb" } },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_value_sinew_would_not_send_is_refused_by_name_without_running_the_handler(string attribute, EnvelopeHeader header)
    {
        await using var shop = new ShopHarness();
        var runs = 0;
        var consumer = new MessageConsumer(
            shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders", WireProfile = new FixedProfile(header) }, shop.Meters)
            .Handle<OrderPlaced>((_, _, _) =>
            {
                runs++;
                return default;
            });

        var decision = await consumer.OnMessageAsync(new IncomingEnvelope { Headers = new Dictionary<string, string>(), Payload = "{}"u8.ToArray(), Received = new StubReceived() }, Ct);

        Assert.Equal((SettlementKind.Reject, RejectReason.InvalidEnvelope), (decision.Kind, decision.Reason));
        Assert.Contains(attribute, decision.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, runs);
    }

    [Theory]
    [InlineData("ce_originsub")]
    [InlineData("ce_claimcheck")]
    [InlineData("content-type")]
    public void The_cloudevents_reader_refuses_a_control_character_in_every_text_attribute(string name)
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.FullHeader())) { [name] = "a\nb" };

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out var error));
        Assert.Contains("control character", error, StringComparison.Ordinal);
    }

    private static EnvelopeHeader Header() => new()
    {
        Id = "m-1",
        Source = "/services/orders",
        Contract = new ContractKey(Contracts.OrderPlacedName, 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, TimeSpan.Zero),
        ContentType = "application/json",
    };

    private sealed class FixedProfile(EnvelopeHeader header) : IWireProfile
    {
        public string Name => "fixed";

        public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => null;

        public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => throw new NotSupportedException();

        public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
        {
            received = new ReceivedWire(header, envelope.Payload);
            failure = null;
            return true;
        }
    }

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}
