using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Encryption;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Lifecycle;

/// <summary>An operator puts an outbox row the relay parked back in the outbox, or gives it up, through the same service as a consumer's record.</summary>
public class OutboxQuarantineReleaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static QuarantineService Service(ShopHarness shop, int shards = 1, CapturingLogger<QuarantineService>? log = null, IMessageStore? store = null) =>
        new(store ?? shop.Store, _ => null, new MessagingTelemetry(shop.Meters), log, shards);

    /// <summary>
    /// Parks a row that a build can read, which is what a record is after its envelope was repaired or the service was upgraded.
    /// </summary>
    private static async Task<OutboxMessage> ParkReadableAsync(ShopHarness shop, string quarantineId, Func<OutboxMessage, OutboxMessage>? change = null)
    {
        await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        ClaimedOutboxMessage? claimed = null;
        for (var shard = 0; claimed is null; shard++)
        {
            claimed = (await shop.Store.ClaimOutboxAsync(new OutboxClaim(shard, "test", 1, 10, TimeSpan.FromSeconds(30)), Ct)).SingleOrDefault();
        }

        var recorded = change?.Invoke(claimed.Message) ?? claimed.Message;
        Assert.True(await shop.Store.QuarantineOutboxAsync(claimed, 1, ParkedOutboxRow.ToEntry(quarantineId, recorded, "It was damaged."), Ct));
        return recorded;
    }

    private static async Task<QuarantineStatus> StatusAsync(ShopHarness shop, string quarantineId) =>
        (await Service(shop).GetAsync(quarantineId, Ct))!.Status;

    [Fact]
    public async Task A_parked_row_keeps_every_field_of_the_outbox_row()
    {
        await using var shop = new ShopHarness();
        var row = new OutboxMessage
        {
            MessageId = "Ünïcode-1",
            Tenant = "acme",
            MessageType = "orders.order-placed",
            ContractVersion = 3,
            Destination = "orders",
            Topic = "orders/placed",
            OrderingKey = "order-7",
            Shard = 2,
            Envelope = new byte[] { 0xFF, 0, 1 },
            Payload = new byte[] { 4, 5, 6 },
            PayloadHash = new byte[] { 7, 8 },
            DueAt = new DateTimeOffset(2026, 12, 5, 10, 0, 0, 123, TimeSpan.Zero).AddTicks(4567),
        };

        var entry = ParkedOutboxRow.ToEntry("q-1", row, "It is damaged.");

        Assert.True(ParkedOutboxRow.Is(entry));
        Assert.True(ParkedOutboxRow.TryRead(entry, out var read));
        Assert.Equal(row with { Envelope = default, Payload = default, PayloadHash = default }, read with { Envelope = default, Payload = default, PayloadHash = default });
        Assert.Equal(row.Envelope, read.Envelope);
        Assert.Equal(row.Payload, read.Payload);
        Assert.Equal(row.PayloadHash, read.PayloadHash);
    }

    /// <summary>The runbook repairs the stored JSON with SQL functions, which reads it in the database's own code page.</summary>
    [Fact]
    public async Task A_parked_row_is_recorded_as_plain_ascii_json()
    {
        await using var shop = new ShopHarness();

        var entry = ParkedOutboxRow.ToEntry("q-1", new OutboxMessage
        {
            MessageId = "Ünïcode-1",
            MessageType = "t",
            ContractVersion = 1,
            Destination = "d",
            Envelope = default,
            Payload = default,
            PayloadHash = default,
            DueAt = shop.Time.GetUtcNow(),
        }, "x");

        Assert.All(entry.Envelope.ToArray(), b => Assert.InRange(b, (byte)0x20, (byte)0x7E));
    }

    [Fact]
    public async Task Releasing_a_repaired_row_sends_it_with_its_original_id()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var row = await ParkReadableAsync(shop, "q-1");
        var log = new CapturingLogger<QuarantineService>();

        var outcome = await Service(shop, log: log).ReplayAsync("q-1", "operator", Ct);

        Assert.Equal(ReplayOutcome.Released, outcome);
        using var relay = shop.CreateRelay();
        Assert.Equal(1, (await relay.RunOnceAsync(Ct)).Sent);
        var delivered = await sink.NextAsync();
        Assert.Equal(row.MessageId, CollectingSink.IdOf(delivered));
        Assert.Equal(row.Payload, delivered.Payload);
        var record = await Service(shop).GetAsync("q-1", Ct);
        Assert.Equal((QuarantineStatus.Replayed, "operator"), (record!.Status, record.ResolvedBy));
        Assert.Equal(1, shop.Measure.Sum("sinew.quarantine.resolved", "sinew.resolution", "released"));
        var line = Assert.Single(log.Lines);
        Assert.Contains("q-1", line, StringComparison.Ordinal);
        Assert.DoesNotContain(row.MessageId, line, StringComparison.Ordinal);
    }

    /// <summary>Putting it back would only park it again, or block the shard of a relay that does not park.</summary>
    [Fact]
    public async Task A_row_that_is_still_damaged_is_not_released()
    {
        await using var shop = new ShopHarness();
        await ParkReadableAsync(shop, "q-1", row => row with { Envelope = new byte[] { 0xFF, 0xFE } });

        Assert.Equal(ReplayOutcome.Unreadable, await Service(shop).ReplayAsync("q-1", "operator", Ct));

        Assert.Equal(QuarantineStatus.Active, await StatusAsync(shop, "q-1"));
    }

    [Theory]
    [InlineData("other-id", null)]
    [InlineData(null, "other-tenant")]
    public async Task A_repaired_envelope_that_names_another_message_or_tenant_is_not_released(string? messageId, string? tenant)
    {
        await using var shop = new ShopHarness();
        await ParkReadableAsync(shop, "q-1", row => row with { MessageId = messageId ?? row.MessageId, Tenant = tenant ?? row.Tenant });

        Assert.Equal(ReplayOutcome.Unreadable, await Service(shop).ReplayAsync("q-1", "operator", Ct));

        Assert.Equal(QuarantineStatus.Active, await StatusAsync(shop, "q-1"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"v":2}""")]
    [InlineData("""{"v":1,"messageId":"m-1"}""")]
    [InlineData("""{"v":1,"messageId":"m-1","messageType":"t","contractVersion":"x","destination":"d","shard":0,"payloadHash":"","dueAt":"2026-12-05T10:00:00Z","envelope":""}""")]
    [InlineData("""{"v":1,"messageId":"m-1","messageType":"t","contractVersion":1,"destination":"d","shard":0,"payloadHash":"","dueAt":"2026-12-05T10:00:00Z","envelope":"%%"}""")]
    [InlineData("""{"v":1,"messageId":"m-1","messageType":"t","contractVersion":1,"destination":"d","shard":0,"payloadHash":"","dueAt":"soon","envelope":""}""")]
    public void A_record_that_a_repair_broke_is_unreadable_and_does_not_throw(string stored)
    {
        var entry = new QuarantineEntry
        {
            QuarantineId = "q-1",
            Consumer = ParkedOutboxRow.Consumer,
            Reason = RejectReason.UnreadableOutboxRow,
            Envelope = Encoding.UTF8.GetBytes(stored),
            Payload = default,
        };

        Assert.False(ParkedOutboxRow.TryRead(entry, out _));
    }

    [Fact]
    public async Task A_row_is_released_once()
    {
        await using var shop = new ShopHarness();
        await ParkReadableAsync(shop, "q-1");

        Assert.Equal(ReplayOutcome.Released, await Service(shop).ReplayAsync("q-1", "operator", Ct));
        Assert.Equal(ReplayOutcome.NotActive, await Service(shop).ReplayAsync("q-1", "operator", Ct));
    }

    [Fact]
    public async Task A_row_whose_message_was_staged_again_is_not_released()
    {
        await using var shop = new ShopHarness();
        var row = await ParkReadableAsync(shop, "q-1");
        await using (var tx = await shop.Store.BeginTransactionAsync(Ct))
        {
            await tx.StageAsync(row, Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(ReplayOutcome.AlreadyInOutbox, await Service(shop).ReplayAsync("q-1", "operator", Ct));

        Assert.Equal(QuarantineStatus.Active, await StatusAsync(shop, "q-1"));
    }

    /// <summary>The shard count may have been lowered since the row was parked, and no relay claims a shard past it.</summary>
    [Theory]
    [InlineData(2, 4, 2)]
    [InlineData(3, 2, null)]
    public async Task A_released_row_keeps_its_shard_unless_no_relay_serves_it(int parkedShard, int shards, int? expected)
    {
        await using var shop = new ShopHarness();
        var row = await ParkReadableAsync(shop, "q-1", r => r with { Shard = parkedShard });
        var shard = expected ?? MessageStager.ShardOf(row.Tenant, row.OrderingKey ?? row.MessageId, shards);

        Assert.Equal(ReplayOutcome.Released, await Service(shop, shards).ReplayAsync("q-1", "operator", Ct));

        Assert.Single(await shop.Store.ClaimOutboxAsync(new OutboxClaim(shard, "test", 9, 10, TimeSpan.FromSeconds(30)), Ct));
    }

    [Fact]
    public async Task Discarding_a_parked_row_gives_it_up()
    {
        await using var shop = new ShopHarness();
        await ParkReadableAsync(shop, "q-1");

        Assert.True(await Service(shop).DiscardAsync("q-1", "operator", "obsolete", Ct));

        Assert.Equal(QuarantineStatus.Discarded, await StatusAsync(shop, "q-1"));
        using var relay = shop.CreateRelay();
        Assert.Equal(0, (await relay.RunOnceAsync(Ct)).Sent);
    }

    [Fact]
    public async Task A_store_that_cannot_release_a_row_is_named_in_the_error()
    {
        await using var shop = new ShopHarness();
        await ParkReadableAsync(shop, "q-1");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Service(shop, store: new FaultInjectingStore(shop.InnerStore)).ReplayAsync("q-1", "operator", Ct));

        Assert.Contains(nameof(IOutboxQuarantineStore), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The whole path through the registration: the relay of the host parks the row, and its quarantine service lists and discards it.</summary>
    [Fact]
    public async Task A_host_with_the_option_on_parks_a_damaged_row_and_delivers_the_ones_behind_it()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, m => m.ConfigureRelay(r => r.UnreadableRows = UnreadableRowPolicy.Quarantine));
        await using (var tx = await shared.Store.BeginTransactionAsync(Ct))
        {
            await tx.StageAsync(new OutboxMessage
            {
                MessageId = "bad-row",
                MessageType = "shipping.shipment-booked",
                ContractVersion = 1,
                Destination = "shipping",
                Envelope = new byte[] { 0xFF },
                Payload = new byte[] { 1 },
                PayloadHash = new byte[16],
                DueAt = shared.Time.GetUtcNow(),
            }, Ct);
            await tx.CommitAsync(Ct);
        }

        var order = Guid.NewGuid();
        await app.PublishAsync(new ShipmentBooked(order, "DHL"), Ct);
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Probe.Completed.Contains(order));
        await app.StopAsync(Ct);

        var quarantine = app.Services.GetRequiredService<QuarantineService>();
        var parked = Assert.Single(await quarantine.ListAsync(new QuarantineQuery { Reason = RejectReason.UnreadableOutboxRow }, Ct));
        Assert.Equal("bad-row", parked.Entry.MessageId);
        Assert.Equal(ReplayOutcome.Unreadable, await quarantine.ReplayAsync(parked.Entry.QuarantineId, "operator", Ct));
        Assert.True(await quarantine.DiscardAsync(parked.Entry.QuarantineId, "operator", null, Ct));
    }

    [Fact]
    public async Task A_host_whose_store_cannot_park_rows_does_not_start_with_the_option_on()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            m => m.ConfigureRelay(r => r.UnreadableRows = UnreadableRowPolicy.Quarantine),
            store: new FaultInjectingStore(shared.Store));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains(nameof(IOutboxQuarantineStore), failure.Message, StringComparison.Ordinal);
    }
}
