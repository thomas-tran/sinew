using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>
/// Clock skew on the consumer side. The relay-side rows (a scheduled message sent early or late, a lease taken by a clock that runs
/// ahead) need a database shared by hosts with their own clocks and are in PostgreSqlFailureMatrixTests.
/// </summary>
public class ClockSkewTests
{
    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static MessageConsumer ConsumerWithClock(ShopHarness shop, FakeTimeProvider clock, out int[] runs)
    {
        var counter = new int[1];
        runs = counter;
        var serializer = new MessageSerializer(Contracts.Shop(), clock, new MessageSerializerOptions { ServiceName = "inventory" });
        return new MessageConsumer(shop.InnerStore, serializer, shop.Stager, clock, new MessageConsumerOptions { Name = "inventory" }, shop.Meters)
            .Handle<OrderPlaced>((_, _, _) =>
            {
                counter[0]++;
                return default;
            });
    }

    private static IncomingEnvelope Envelope(SerializedMessage message) => new()
    {
        Headers = CloudEventsHeaders.Write(message.Header),
        Payload = message.Payload,
        DeliveryCount = 1,
        Received = new StubReceived(),
    };

    [Fact]
    public async Task A_consumer_whose_clock_runs_ahead_of_the_expiry_rejects_a_message_the_producers_clock_still_considers_valid()
    {
        await using var shop = new ShopHarness();
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), new StageOptions { ExpiresIn = TimeSpan.FromMinutes(5) });
        var skewed = new FakeTimeProvider(shop.Time.GetUtcNow() + TimeSpan.FromMinutes(6));
        var consumer = ConsumerWithClock(shop, skewed, out var runs);

        var decision = await consumer.OnMessageAsync(Envelope(message), TestContext.Current.CancellationToken);

        // The producer's own clock says one minute of validity is left. Expiry has no tolerance for skew, so keep hosts on NTP.
        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.Expired, decision.Reason);
        Assert.Equal(0, runs[0]);
    }

    [Fact]
    public async Task A_consumer_whose_clock_runs_behind_still_handles_a_message_at_once_because_the_consumer_never_waits_for_the_due_time()
    {
        await using var shop = new ShopHarness();
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), new StageOptions { DeliverAt = shop.Time.GetUtcNow() + TimeSpan.FromMinutes(10) });
        var behind = new FakeTimeProvider(shop.Time.GetUtcNow() - TimeSpan.FromMinutes(30));
        var consumer = ConsumerWithClock(shop, behind, out var runs);

        var decision = await consumer.OnMessageAsync(Envelope(message), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(1, runs[0]);
    }
}
