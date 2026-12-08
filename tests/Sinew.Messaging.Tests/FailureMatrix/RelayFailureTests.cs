using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Sinew.Messaging.Tests.Encryption;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>Relay rows of the failure matrix that the other relay tests do not reach.</summary>
public class RelayFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task StageUnreadableRowAsync(ShopHarness shop, string id, int shard, byte[] payload)
    {
        await using var tx = await shop.Store.BeginTransactionAsync(Ct);
        await tx.StageAsync(
            new OutboxMessage
            {
                MessageId = id,
                MessageType = Contracts.OrderPlacedName,
                ContractVersion = 1,
                Destination = "orders",
                Shard = shard,
                Envelope = new byte[] { 0xFF, 0xFE, 0xFD },
                Payload = payload,
                PayloadHash = new byte[16],
                DueAt = shop.Time.GetUtcNow(),
            },
            Ct);
        await tx.CommitAsync(Ct);
    }

    // The shard comes from the order's ordering key, so a few tries find each shard.
    private static async Task<string> StageOrderInShardAsync(ShopHarness shop, int shard, int shards)
    {
        while (true)
        {
            var order = new OrderPlaced(Guid.NewGuid(), "SKU-1", 1);
            if (MessageStager.ShardOf(null, order.OrderId.ToString(), shards) == shard)
            {
                return await shop.StageAsync(order);
            }
        }
    }

    private static OutboxRelay RelayWithLog(ShopHarness shop, int shards, CapturingLogger<OutboxRelay> log) =>
        new(shop.Store, shop.Transport, shop.Time, new RelayOptions { Instance = "relay-a", Shards = shards }, shop.Meters, log);

    /// <summary>
    /// A row whose stored envelope cannot be read blocks its own shard: the relay has no quarantine for outbox rows, and the rows behind it
    /// in that shard wait so a key order never inverts. The cycle does not throw, so the other shards keep sending; the failure is logged,
    /// counted and shown by the relay check.
    /// </summary>
    [Fact]
    public async Task A_row_with_an_unreadable_envelope_holds_back_its_own_shard_and_the_rows_behind_it()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        const string badId = "bad-row";
        await StageUnreadableRowAsync(shop, badId, shard: 0, System.Text.Encoding.UTF8.GetBytes("SKU-PAYLOAD-4e19c2"));
        var behind = await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        var log = new CapturingLogger<OutboxRelay>();
        using var relay = RelayWithLog(shop, 1, log);

        var first = await relay.RunOnceAsync(Ct);
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        var second = await relay.RunOnceAsync(Ct);

        Assert.Equal(0, first.Sent + second.Sent);
        Assert.Empty(sink.Deliveries);
        Assert.DoesNotContain(behind, sink.Deliveries.Select(CollectingSink.IdOf));
        Assert.Equal(2, log.Lines.Count(l => l.Contains(badId, StringComparison.Ordinal)));
        Assert.DoesNotContain(log.Lines, l => l.Contains("SKU-PAYLOAD-4e19c2", StringComparison.Ordinal));
    }

    /// <summary>One shard's unreadable row must not stop the shards after it. Before the fix the cycle threw at the first failing shard.</summary>
    [Fact]
    public async Task An_unreadable_row_in_one_shard_does_not_stop_the_other_shards()
    {
        const int shards = 2;
        await using var shop = new ShopHarness(shards);
        var sink = await shop.ListenAsync("orders");
        await StageUnreadableRowAsync(shop, "bad-row", shard: 0, [1, 2, 3]);
        var good = await StageOrderInShardAsync(shop, shard: 1, shards);
        using var relay = RelayWithLog(shop, shards, new CapturingLogger<OutboxRelay>());

        var result = await relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync(1);

        Assert.Equal(1, result.Sent);
        Assert.Equal([good], delivered.Select(CollectingSink.IdOf));
    }

    /// <summary>Isolation must not depend on shard order: a bad last shard leaves the shards before it served.</summary>
    [Fact]
    public async Task An_unreadable_row_in_the_last_shard_does_not_stop_the_shards_before_it()
    {
        const int shards = 3;
        await using var shop = new ShopHarness(shards);
        var sink = await shop.ListenAsync("orders");
        await StageUnreadableRowAsync(shop, "bad-row", shard: 2, [1, 2, 3]);
        var first = await StageOrderInShardAsync(shop, shard: 0, shards);
        var middle = await StageOrderInShardAsync(shop, shard: 1, shards);
        using var relay = RelayWithLog(shop, shards, new CapturingLogger<OutboxRelay>());

        var result = await relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync(2);

        Assert.Equal(2, result.Sent);
        Assert.Equivalent(new[] { first, middle }, delivered.Select(CollectingSink.IdOf).ToArray());
    }

    /// <summary>Isolation must not be silent: the failure is a counter per shard and a log line that names the shard.</summary>
    [Fact]
    public async Task An_unreadable_row_is_counted_per_shard_and_logged_at_error()
    {
        const int shards = 2;
        await using var shop = new ShopHarness(shards);
        await StageUnreadableRowAsync(shop, "bad-row", shard: 1, [1, 2, 3]);
        var log = new CapturingLogger<OutboxRelay>();
        using var relay = RelayWithLog(shop, shards, log);

        await relay.RunOnceAsync(Ct);

        Assert.Equal(1, shop.Measure.Sum("sinew.relay.shard.failures"));
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.shard.failures", "sinew.shard", 1));
        Assert.Contains(log.Lines, l => l.Contains("shard 1", StringComparison.Ordinal) && l.Contains("bad-row", StringComparison.Ordinal));
        Assert.Contains(LogLevel.Error, log.Levels);
    }

    /// <summary>A shard that cannot read a row backs off like a shard that cannot send, instead of failing again at once.</summary>
    [Fact]
    public async Task A_shard_with_an_unreadable_row_backs_off_before_it_is_tried_again()
    {
        await using var shop = new ShopHarness();
        await StageUnreadableRowAsync(shop, "bad-row", shard: 0, [1, 2, 3]);
        using var relay = RelayWithLog(shop, 1, new CapturingLogger<OutboxRelay>());

        await relay.RunOnceAsync(Ct);
        await relay.RunOnceAsync(Ct);

        Assert.Equal(1, shop.Measure.Sum("sinew.relay.shard.failures"));
        Assert.Equal(1, relay.GetStatus().ShardsBackingOff);
    }

    /// <summary>The relay check must report the blocked shard: the cycle no longer throws, so the check is the alert.</summary>
    [Fact]
    public async Task The_relay_check_is_unhealthy_while_a_shard_cannot_read_a_row()
    {
        await using var shop = new ShopHarness();
        await StageUnreadableRowAsync(shop, "bad-row", shard: 0, [1, 2, 3]);
        using var relay = RelayWithLog(shop, 1, new CapturingLogger<OutboxRelay>());
        await relay.RunOnceAsync(Ct);
        var check = new OutboxRelayHealthCheck(relay);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = new HealthCheckRegistration("relay", check, null, null) }, Ct);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(1, result.Data["shards_failing"]);
    }

    /// <summary>The gauge is the alert for a blocked shard that nobody reads logs for.</summary>
    [Fact]
    public async Task The_failing_shards_gauge_counts_blocked_shards()
    {
        await using var shop = new ShopHarness();
        await StageUnreadableRowAsync(shop, "bad-row", shard: 0, [1, 2, 3]);
        using var relay = RelayWithLog(shop, 1, new CapturingLogger<OutboxRelay>());

        await relay.RunOnceAsync(Ct);

        Assert.Equal(1, shop.Measure.ObserveAny("sinew.relay.shards.failing"));
    }
}
