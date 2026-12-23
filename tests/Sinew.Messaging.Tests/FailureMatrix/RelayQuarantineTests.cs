using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sinew.Messaging.Tests.Encryption;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>
/// The relay with <see cref="UnreadableRowPolicy.Quarantine"/>: a row no build can read is parked and its shard continues. Anything the
/// relay cannot blame on the row itself blocks the shard, as without the option.
/// </summary>
public class RelayQuarantineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] DamagedEnvelope = [0xFF, 0xFE, 0xFD];

    // Valid JSON in the next format version: this build cannot read it, a newer one can.
    private static readonly byte[] NewerEnvelope = """{"specversion":"1.0","sinewenvversion":"3","ident":"m-1"}"""u8.ToArray();

    private static async Task StageRowAsync(ShopHarness shop, string id, byte[] envelope, byte[]? payload = null, int shard = 0, string? tenant = null)
    {
        await using var tx = await shop.Store.BeginTransactionAsync(Ct);
        await tx.StageAsync(
            new OutboxMessage
            {
                MessageId = id,
                Tenant = tenant,
                MessageType = Contracts.OrderPlacedName,
                ContractVersion = 1,
                Destination = "orders",
                Topic = "orders/placed",
                OrderingKey = "order-7",
                Shard = shard,
                Envelope = envelope,
                Payload = payload ?? [1, 2, 3],
                PayloadHash = new byte[16],
                DueAt = shop.Time.GetUtcNow(),
            },
            Ct);
        await tx.CommitAsync(Ct);
    }

    private static Task<string> StageOrderAsync(ShopHarness shop) => shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

    private static OutboxRelay QuarantiningRelay(ShopHarness shop, CapturingLogger<OutboxRelay>? log = null, string instance = "relay-a", WireProfiles? profiles = null, int batchSize = 100) =>
        new(
            shop.Store,
            shop.Transport,
            shop.Time,
            new RelayOptions { Instance = instance, Shards = shop.Stager.Shards, UnreadableRows = UnreadableRowPolicy.Quarantine, WireProfiles = profiles, BatchSize = batchSize },
            shop.Meters,
            log);

    private static async Task<IReadOnlyList<QuarantineRecord>> ParkedAsync(ShopHarness shop)
    {
        await using var tx = await shop.Store.BeginTransactionAsync(Ct);
        return await ((IQuarantineTransaction)tx).ListQuarantineAsync(new QuarantineQuery { Status = null }, Ct);
    }

    [Fact]
    public async Task A_damaged_row_is_parked_and_the_rows_behind_it_are_sent()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await StageRowAsync(shop, "bad-row", DamagedEnvelope, payload: [7, 8, 9], tenant: "acme");
        var behind = await StageOrderAsync(shop);
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((1, 1, 0), (result.Sent, result.Parked, result.Released));
        Assert.Equal([behind], (await sink.NextAsync(1)).Select(CollectingSink.IdOf));
        var record = Assert.Single(await ParkedAsync(shop));
        Assert.Equal(QuarantineStatus.Active, record.Status);
        Assert.Equal("bad-row", record.Entry.MessageId);
        Assert.Equal("acme", record.Entry.Tenant);
        Assert.Equal(RejectReason.UnreadableOutboxRow, record.Entry.Reason);
        Assert.Equal("The envelope is not valid JSON.", record.Entry.Description);
        Assert.Equal(new byte[] { 7, 8, 9 }, record.Entry.Payload);
        Assert.True(ParkedOutboxRow.TryRead(record.Entry, out var row));
        Assert.Equal(DamagedEnvelope, row.Envelope);
    }

    [Fact]
    public async Task A_parked_row_is_not_claimed_again()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        using var relay = QuarantiningRelay(shop);

        await relay.RunOnceAsync(Ct);
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        var second = await relay.RunOnceAsync(Ct);

        Assert.Equal(default, second);
        Assert.Single(await ParkedAsync(shop));
    }

    [Fact]
    public async Task By_default_a_damaged_row_blocks_its_shard_and_is_not_parked()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        await StageOrderAsync(shop);
        using var relay = shop.CreateRelay();

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 2), (result.Sent, result.Parked, result.Released));
        Assert.Equal(1, relay.GetStatus().ShardsFailing);
        Assert.Empty(await ParkedAsync(shop));
    }

    [Fact]
    public async Task A_shard_whose_damaged_row_was_parked_is_healthy()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        using var relay = QuarantiningRelay(shop);
        await relay.RunOnceAsync(Ct);
        var check = new OutboxRelayHealthCheck(relay);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = new HealthCheckRegistration("relay", check, null, null) }, Ct);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(0, shop.Measure.Sum("sinew.relay.shard.failures"));
    }

    /// <summary>During a rolling deployment an old relay meets the rows of the new build. Parking them would empty the outbox into the quarantine.</summary>
    [Fact]
    public async Task A_row_in_a_newer_format_blocks_the_shard_and_is_not_parked()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "newer-row", NewerEnvelope);
        await StageOrderAsync(shop);
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 2), (result.Sent, result.Parked, result.Released));
        Assert.Equal(1, relay.GetStatus().ShardsFailing);
        Assert.Empty(await ParkedAsync(shop));
    }

    [Fact]
    public async Task A_damaged_row_is_parked_while_a_newer_row_in_the_same_claim_still_blocks_the_shard()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        await StageRowAsync(shop, "newer-row", NewerEnvelope);
        await StageOrderAsync(shop);
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 1, 2), (result.Sent, result.Parked, result.Released));
        Assert.Equal(1, relay.GetStatus().ShardsFailing);
        Assert.Equal(["bad-row"], (await ParkedAsync(shop)).Select(r => r.Entry.MessageId));
    }

    private sealed class FailingProfile : IWireProfile
    {
        public string Name => "failing";

        public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => null;

        public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => throw new InvalidOperationException("The profile has a bug.");

        public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure) => throw new NotSupportedException();
    }

    /// <summary>The row is fine; the code is not. A deployment fixes it, so nothing is parked.</summary>
    [Fact]
    public async Task A_row_its_wire_profile_cannot_write_blocks_the_shard_and_is_not_parked()
    {
        await using var shop = new ShopHarness();
        await StageOrderAsync(shop);
        using var relay = QuarantiningRelay(shop, profiles: new WireProfiles(new FailingProfile()));

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 1), (result.Sent, result.Parked, result.Released));
        Assert.Empty(await ParkedAsync(shop));
    }

    [Fact]
    public async Task A_transport_failure_parks_nothing()
    {
        await using var shop = new ShopHarness();
        await StageOrderAsync(shop);
        shop.Transport.BeforeSend = _ => new IOException("broker down");
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 1), (result.Sent, result.Parked, result.Released));
        Assert.Empty(await ParkedAsync(shop));
    }

    /// <summary>A store outage says nothing about a row, so the shard blocks, keeps every row and tries again after its backoff.</summary>
    [Fact]
    public async Task A_store_failure_while_parking_blocks_the_shard_and_the_row_is_parked_once_the_store_is_back()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        var behind = await StageOrderAsync(shop);
        shop.Store.OnQuarantine = _ => throw new IOException("simulated store outage");
        var log = new CapturingLogger<OutboxRelay>();
        using var relay = QuarantiningRelay(shop, log);

        var during = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 2), (during.Sent, during.Parked, during.Released));
        Assert.Equal(1, relay.GetStatus().ShardsFailing);
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.shard.failures"));
        Assert.Empty(await ParkedAsync(shop));
        Assert.Contains(log.Lines, l => l.Contains("could not move", StringComparison.Ordinal) && l.Contains("shard 0", StringComparison.Ordinal));

        shop.Store.OnQuarantine = null;
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        var after = await relay.RunOnceAsync(Ct);

        Assert.Equal((1, 1, 0), (after.Sent, after.Parked, after.Released));
        Assert.Equal([behind], (await sink.NextAsync(1)).Select(CollectingSink.IdOf));
        Assert.Equal(0, relay.GetStatus().ShardsFailing);
    }

    [Fact]
    public async Task A_store_failure_while_parking_does_not_stop_the_other_shards()
    {
        const int shards = 2;
        await using var shop = new ShopHarness(shards);
        await StageRowAsync(shop, "bad-row", DamagedEnvelope, shard: 0);
        string? good = null;
        while (good is null)
        {
            var order = new OrderPlaced(Guid.NewGuid(), "SKU-1", 1);
            if (MessageStager.ShardOf(null, order.OrderId.ToString(), shards) == 1)
            {
                good = await shop.StageAsync(order);
            }
        }

        shop.Store.OnQuarantine = _ => throw new IOException("simulated store outage");
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
    }

    /// <summary>A crash before or after the move commits leaves the row in one place, and the next relay sends the rest once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_relay_that_dies_while_parking_loses_no_row_and_parks_none_twice(bool afterTheMove)
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        var behind = await StageOrderAsync(shop);
        shop.Store.OnQuarantine = async move =>
        {
            if (afterTheMove)
            {
                await move();
            }

            throw new IOException("the process died");
        };
        shop.Store.FailNextRelease = true;
        using (var dying = QuarantiningRelay(shop))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => dying.RunOnceAsync(Ct));
        }

        shop.Store.OnQuarantine = null;
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        using var next = QuarantiningRelay(shop, instance: "relay-b");
        var result = await next.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
        Assert.Equal(afterTheMove ? 0 : 1, result.Parked);
        Assert.Equal([behind], (await sink.NextAsync(1)).Select(CollectingSink.IdOf));
        Assert.Equal(["bad-row"], (await ParkedAsync(shop)).Select(r => r.Entry.MessageId));
    }

    [Fact]
    public async Task A_relay_that_lost_its_lease_parks_nothing_and_sends_nothing()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        await StageOrderAsync(shop);
        shop.Store.OnQuarantine = async move =>
        {
            shop.Time.Advance(TimeSpan.FromMinutes(1));
            var lease = await shop.Store.Leases.TryAcquireAsync("relay:0", "relay-b", TimeSpan.FromSeconds(30), Ct);
            await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", lease!.FencingToken, 100, TimeSpan.FromSeconds(30)), Ct);
            return await move();
        };
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 0, 0, 1), (result.Sent, result.Parked, result.Released, result.LeasesLost));
        Assert.Empty(await ParkedAsync(shop));
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.lease.lost"));
    }

    /// <summary>Parking takes time the claim did not plan for, so the lease is renewed before anything is sent under it.</summary>
    [Fact]
    public async Task A_relay_whose_lease_lapsed_while_parking_sends_nothing()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        await StageOrderAsync(shop);
        shop.Store.OnQuarantine = async move =>
        {
            var moved = await move();
            shop.Time.Advance(TimeSpan.FromMinutes(1));
            return moved;
        };
        using var relay = QuarantiningRelay(shop);

        var result = await relay.RunOnceAsync(Ct);

        Assert.Equal((0, 1, 1), (result.Sent, result.Parked, result.LeasesLost));
    }

    [Fact]
    public async Task Cancelling_while_parking_hands_the_rows_and_the_lease_back()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-row", DamagedEnvelope);
        await StageOrderAsync(shop);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        shop.Store.OnQuarantine = async _ =>
        {
            await cancel.CancelAsync();
            throw new OperationCanceledException(cancel.Token);
        };
        using (var relay = QuarantiningRelay(shop))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relay.RunOnceAsync(cancel.Token));
        }

        shop.Store.OnQuarantine = null;
        using var next = QuarantiningRelay(shop, instance: "relay-b");
        var result = await next.RunOnceAsync(Ct);

        Assert.Equal((1, 1), (result.Sent, result.Parked));
    }

    [Fact]
    public async Task Parking_is_logged_and_counted_without_the_message_id_or_payload()
    {
        await using var shop = new ShopHarness();
        const string id = "invoice-4711";
        var envelope = Encoding.UTF8.GetBytes("""{"specversion":"1.0","id":"invoice-4711","headers":{"customer":"CUST-9"}}""");
        await StageRowAsync(shop, id, envelope, payload: "SKU-PAYLOAD-4e19c2"u8.ToArray(), tenant: "acme");
        var log = new CapturingLogger<OutboxRelay>();
        using var relay = QuarantiningRelay(shop, log);

        await relay.RunOnceAsync(Ct);

        var parked = Assert.Single(await ParkedAsync(shop)).Entry.QuarantineId;
        var line = Assert.Single(log.Lines);
        Assert.Contains(parked, line, StringComparison.Ordinal);
        Assert.Contains("shard 0", line, StringComparison.Ordinal);
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.rows.quarantined", "sinew.shard", 0));
        Assert.Equal(1, shop.Measure.Sum("sinew.quarantine.added", "sinew.reason", RejectReason.UnreadableOutboxRow));
        string[] secrets = [id, "CUST-9", "SKU-PAYLOAD-4e19c2", "acme"];
        Assert.DoesNotContain(log.Lines.Concat(shop.Measure.AllTags()), text => secrets.Any(s => text.Contains(s, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_run_loop_goes_on_at_the_active_pace_after_a_cycle_that_only_parked_rows()
    {
        await using var shop = new ShopHarness();
        await StageRowAsync(shop, "bad-1", DamagedEnvelope);
        await StageRowAsync(shop, "bad-2", DamagedEnvelope);
        var parks = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shop.Store.OnQuarantine = async move =>
        {
            var moved = await move();
            if (Interlocked.Increment(ref parks) == 2)
            {
                both.SetResult();
            }

            return moved;
        };
        using var relay = QuarantiningRelay(shop, batchSize: 1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = relay.RunAsync(stop.Token);

        // Less than the idle interval in total, so a loop that took the cycle for an idle one does not get to the second row.
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        for (var i = 0; i < 18 && !both.Task.IsCompleted; i++)
        {
            await ticker.WaitForNextTickAsync(Ct);
            shop.Time.Advance(TimeSpan.FromMilliseconds(50));
        }

        var parkedInTime = both.Task.IsCompleted;
        await stop.CancelAsync();
        await loop;

        Assert.True(parkedInTime);
    }

    [Fact]
    public void A_store_that_cannot_park_a_row_is_refused_when_the_relay_is_created()
    {
        var shop = new ShopHarness();
        var store = new FaultInjectingStore(shop.InnerStore);

        var failure = Assert.Throws<InvalidOperationException>(() =>
            shop.CreateRelay(configure: o => o.UnreadableRows = UnreadableRowPolicy.Quarantine, store: store));

        Assert.Contains(nameof(IOutboxQuarantineStore), failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(RelayOptions.UnreadableRows), failure.Message, StringComparison.Ordinal);
        using var blocking = shop.CreateRelay(store: store);
    }

    [Fact]
    public void An_unknown_policy_is_refused() =>
        Assert.Equal(
            nameof(RelayOptions.UnreadableRows),
            Assert.Throws<ArgumentOutOfRangeException>(() => new ShopHarness().CreateRelay(configure: o => o.UnreadableRows = (UnreadableRowPolicy)7)).ParamName);
}
