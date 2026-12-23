using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Lifecycle;

/// <summary>Operators list, replay and discard what consumers parked. A replay goes through the consumer that rejected the message.</summary>
public class QuarantineServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Scenario : IAsyncDisposable
    {
        public Scenario(ShopHarness shop)
        {
            Shop = shop;
            Handled = [];
            Consumer = Consumer(shop, o => o.QuarantineRejected = true)
                .Handle<OrderPlaced>((m, _, _) =>
                {
                    if (m.Sku == "BAD" && !Fixed)
                    {
                        throw new RejectMessageException("bad-sku", "The SKU is not in the catalogue.");
                    }

                    Handled.Add(m.OrderId);
                    return default;
                });
            Service = new QuarantineService(shop.Store, name => name == "inventory" ? Consumer : null, new MessagingTelemetry(shop.Meters));
        }

        public ShopHarness Shop { get; }

        public MessageConsumer Consumer { get; }

        public QuarantineService Service { get; }

        public List<Guid> Handled { get; }

        /// <summary>Models the deploy that fixes the bug the poison message tripped.</summary>
        public bool Fixed { get; set; }

        public async Task<(SerializedMessage Message, Guid OrderId)> DeliverAsync(string sku)
        {
            var orderId = Guid.NewGuid();
            var message = Shop.Serializer.Serialize(new OrderPlaced(orderId, sku, 1));
            await Consumer.OnMessageAsync(Envelope(message), Ct);
            return (message, orderId);
        }

        public ValueTask DisposeAsync() => Shop.DisposeAsync();
    }

    private static Scenario Create() => new(new ShopHarness());

    [Fact]
    public async Task A_poison_message_is_parked_and_the_messages_after_it_are_handled()
    {
        await using var s = Create();

        await s.DeliverAsync("BAD");
        var (_, good) = await s.DeliverAsync("SKU-1");

        // Parking is not blocking: the consumer returned for both, and the second one was handled.
        Assert.Equal([good], s.Handled);
        var parked = Assert.Single(await s.Service.ListAsync(ct: Ct));
        Assert.Equal("bad-sku", parked.Entry.Reason);
    }

    [Fact]
    public async Task Replaying_after_the_fix_handles_the_message_and_resolves_the_record()
    {
        await using var s = Create();
        var (_, orderId) = await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        s.Fixed = true;
        var outcome = await s.Service.ReplayAsync(id, "operator", Ct);

        Assert.Equal(ReplayOutcome.Handled, outcome);
        Assert.Equal([orderId], s.Handled);
        Assert.Empty(await s.Service.ListAsync(ct: Ct));
        var record = await s.Service.GetAsync(id, Ct);
        Assert.Equal(QuarantineStatus.Replayed, record!.Status);
        Assert.NotNull(record.ResolvedAt);
        Assert.Equal(1, s.Shop.Measure.Sum("sinew.quarantine.resolved", "sinew.resolution", "replayed"));
    }

    [Fact]
    public async Task Replaying_before_the_fix_leaves_the_record_active_and_does_not_park_it_again()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        var outcome = await s.Service.ReplayAsync(id, "operator", Ct);

        Assert.Equal(ReplayOutcome.StillFailing, outcome);
        Assert.Equal(QuarantineStatus.Active, (await s.Service.GetAsync(id, Ct))!.Status);
        Assert.Single(await s.Service.ListAsync(ct: Ct));
        Assert.Empty(s.Handled);
    }

    [Fact]
    public async Task A_replayed_message_is_handled_once_even_if_replayed_again()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;
        s.Fixed = true;

        await s.Service.ReplayAsync(id, "operator", Ct);
        var again = await s.Service.ReplayAsync(id, "operator", Ct);

        Assert.Equal(ReplayOutcome.NotActive, again);
        Assert.Single(s.Handled);
    }

    [Fact]
    public async Task A_replay_that_committed_but_was_not_resolved_acknowledges_on_the_next_replay_without_running_the_handler_twice()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;
        s.Fixed = true;
        // The crash window: the handler committed, the record was not resolved.
        var record = (await s.Service.GetAsync(id, Ct))!;
        QuarantineEnvelope.TryRead(record.Entry.Envelope, record.Entry.Payload, 1, new SpyReceived(), out var envelope);
        await s.Consumer.OnMessageAsync(envelope, Ct);

        var outcome = await s.Service.ReplayAsync(id, "operator", Ct);

        Assert.Equal(ReplayOutcome.Handled, outcome);
        Assert.Single(s.Handled);
        Assert.Equal(QuarantineStatus.Replayed, (await s.Service.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task A_discard_that_resolves_the_record_after_the_replay_read_it_wins_and_the_handler_does_not_run()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var record = Assert.Single(await s.Service.ListAsync(ct: Ct));
        s.Fixed = true;
        QuarantineEnvelope.TryRead(record.Entry.Envelope, record.Entry.Payload, 1, new SpyReceived(), out var envelope);

        // The window between the replay's status check and its claim: an operator discards the record.
        Assert.True(await s.Service.DiscardAsync(record.Entry.QuarantineId, "discarder", ct: Ct));
        await Assert.ThrowsAsync<ReplayClaimLostException>(
            async () => await s.Consumer.ReplayAsync(envelope, new ReplayClaim(record.Entry.QuarantineId, "replayer"), Ct));

        Assert.Empty(s.Handled);
        Assert.Equal(QuarantineStatus.Discarded, (await s.Service.GetAsync(record.Entry.QuarantineId, Ct))!.Status);
    }

    [Fact]
    public async Task A_discard_while_the_replay_runs_does_not_resolve_the_record_and_the_replay_resolves_it()
    {
        await using var shop = new ShopHarness();
        QuarantineService? service = null;
        string? quarantineId = null;
        bool? discarded = null;
        var consumer = Consumer(shop, o => o.QuarantineRejected = true)
            .Handle<OrderPlaced>(async (_, _, ct) =>
            {
                if (quarantineId is null)
                {
                    throw new RejectMessageException("bad-sku", "Rejected on first delivery.");
                }

                discarded = await service!.DiscardAsync(quarantineId, "discarder", ct: ct);
            });
        service = new QuarantineService(shop.Store, _ => consumer, new MessagingTelemetry(shop.Meters));
        await consumer.OnMessageAsync(Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "BAD", 1))), Ct);
        quarantineId = Assert.Single(await service.ListAsync(ct: Ct)).Entry.QuarantineId;

        var outcome = await service.ReplayAsync(quarantineId, "replayer", Ct);

        Assert.Equal(ReplayOutcome.Handled, outcome);
        Assert.False(discarded);
        var record = (await service.GetAsync(quarantineId, Ct))!;
        Assert.Equal(QuarantineStatus.Replayed, record.Status);
        Assert.Equal("replayer", record.ResolvedBy);
    }

    [Fact]
    public async Task Two_replays_at_once_run_the_handler_once_and_the_second_reports_not_active()
    {
        await using var shop = new ShopHarness();
        using var inHandler = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        var rejected = false;
        var handled = 0;
        var consumer = Consumer(shop, o => o.QuarantineRejected = true)
            .Handle<OrderPlaced>(async (_, _, ct) =>
            {
                if (!rejected)
                {
                    rejected = true;
                    throw new RejectMessageException("bad-sku", "Rejected on first delivery.");
                }

                Interlocked.Increment(ref handled);
                inHandler.Release();
                await release.WaitAsync(ct);
            });
        var service = new QuarantineService(shop.Store, _ => consumer, new MessagingTelemetry(shop.Meters));
        await consumer.OnMessageAsync(Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "BAD", 1))), Ct);
        var id = Assert.Single(await service.ListAsync(ct: Ct)).Entry.QuarantineId;

        var first = service.ReplayAsync(id, "first", Ct).AsTask();
        await inHandler.WaitAsync(Ct);
        var second = await service.ReplayAsync(id, "second", Ct);
        release.Release();

        Assert.Equal(ReplayOutcome.NotActive, second);
        Assert.Equal(ReplayOutcome.Handled, await first);
        Assert.Equal(1, handled);
        Assert.Equal("first", (await service.GetAsync(id, Ct))!.ResolvedBy);
    }

    [Fact]
    public async Task A_replay_whose_success_hook_fails_after_the_handler_committed_reports_handled()
    {
        await using var shop = new ShopHarness();
        var rejected = false;
        var consumer = Consumer(shop, o =>
            {
                o.QuarantineRejected = true;
                o.OnSucceeded = (_, _) => rejected ? throw new InvalidOperationException("The hook failed.") : default;
            })
            .Handle<OrderPlaced>((_, _, _) =>
            {
                if (!rejected)
                {
                    rejected = true;
                    throw new RejectMessageException("bad-sku", "Rejected on first delivery.");
                }

                return default;
            });
        var service = new QuarantineService(shop.Store, _ => consumer, new MessagingTelemetry(shop.Meters));
        await consumer.OnMessageAsync(Envelope(shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "BAD", 1))), Ct);
        var id = Assert.Single(await service.ListAsync(ct: Ct)).Entry.QuarantineId;

        var outcome = await service.ReplayAsync(id, "operator", Ct);

        // The handler's work and the claim committed together; the record and the outcome agree.
        Assert.Equal(ReplayOutcome.Handled, outcome);
        Assert.Equal(QuarantineStatus.Replayed, (await service.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task A_message_over_the_receive_limit_is_quarantined_with_its_size_but_not_its_payload()
    {
        await using var s = Create();
        var message = s.Shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        var oversized = new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(message.Header),
            Payload = new byte[(1024 * 1024) + 1],
            DeliveryCount = 1,
            Received = new SpyReceived(),
        };

        await s.Consumer.OnMessageAsync(oversized, Ct);

        var record = Assert.Single(await s.Service.ListAsync(ct: Ct));
        Assert.Equal(RejectReason.Oversize, record.Entry.Reason);
        Assert.True(record.Entry.Payload.IsEmpty);
        Assert.Contains("1048577 bytes", record.Entry.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listing_can_leave_out_the_envelope_and_payload()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");

        var listed = Assert.Single(await s.Service.ListAsync(new QuarantineQuery { IncludeEnvelopeAndPayload = false }, Ct));
        var full = Assert.Single(await s.Service.ListAsync(ct: Ct));

        Assert.True(listed.Entry.Payload.IsEmpty && listed.Entry.Envelope.IsEmpty);
        Assert.False(full.Entry.Payload.IsEmpty || full.Entry.Envelope.IsEmpty);
    }

    [Fact]
    public async Task Discarding_resolves_the_record_without_handling_it()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        Assert.True(await s.Service.DiscardAsync(id, "operator", ct: Ct));
        Assert.False(await s.Service.DiscardAsync(id, "operator", ct: Ct));

        Assert.Empty(s.Handled);
        Assert.Equal(QuarantineStatus.Discarded, (await s.Service.GetAsync(id, Ct))!.Status);
        Assert.Equal(ReplayOutcome.NotActive, await s.Service.ReplayAsync(id, "operator", Ct));
        Assert.Equal(1, s.Shop.Measure.Sum("sinew.quarantine.resolved", "sinew.resolution", "discarded"));
    }

    [Fact]
    public async Task A_replay_records_the_actor_and_the_outcome_on_the_record()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;
        s.Fixed = true;

        await s.Service.ReplayAsync(id, "svc-ops", Ct);

        var record = (await s.Service.GetAsync(id, Ct))!;
        Assert.Equal((QuarantineStatus.Replayed, "svc-ops"), (record.Status, record.ResolvedBy));
        Assert.NotNull(record.ResolvedAt);
    }

    [Fact]
    public async Task A_replay_that_still_fails_records_no_actor()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        Assert.Equal(ReplayOutcome.StillFailing, await s.Service.ReplayAsync(id, "svc-ops", Ct));

        var record = (await s.Service.GetAsync(id, Ct))!;
        Assert.Equal(QuarantineStatus.Active, record.Status);
        Assert.Null(record.ResolvedBy);
    }

    [Fact]
    public async Task A_discard_records_the_actor_and_the_note()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        await s.Service.DiscardAsync(id, "alice", "test order from the sandbox", Ct);

        var record = (await s.Service.GetAsync(id, Ct))!;
        Assert.Equal((QuarantineStatus.Discarded, "alice", "test order from the sandbox"), (record.Status, record.ResolvedBy, record.ResolutionNote));
    }

    [Fact]
    public async Task Replay_and_discard_refuse_an_empty_actor()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;

        await Assert.ThrowsAsync<ArgumentException>(async () => await s.Service.ReplayAsync(id, " ", Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await s.Service.DiscardAsync(id, "", ct: Ct));
        Assert.Equal(QuarantineStatus.Active, (await s.Service.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task An_unknown_id_is_reported_not_thrown()
    {
        await using var s = Create();

        Assert.Equal(ReplayOutcome.NotFound, await s.Service.ReplayAsync("q-missing", "operator", Ct));
        Assert.False(await s.Service.DiscardAsync("q-missing", "operator", ct: Ct));
        Assert.Null(await s.Service.GetAsync("q-missing", Ct));
    }

    [Fact]
    public async Task A_record_of_a_consumer_this_service_does_not_have_stays_active()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        var id = Assert.Single(await s.Service.ListAsync(ct: Ct)).Entry.QuarantineId;
        var other = new QuarantineService(s.Shop.Store, _ => null, new MessagingTelemetry(s.Shop.Meters));

        Assert.Equal(ReplayOutcome.UnknownConsumer, await other.ReplayAsync(id, "operator", Ct));

        Assert.Equal(QuarantineStatus.Active, (await s.Service.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task A_stored_envelope_this_version_cannot_read_is_reported_and_can_be_discarded()
    {
        await using var s = Create();
        await using (var tx = await s.Shop.Store.BeginTransactionAsync(Ct))
        {
            await ((IQuarantineTransaction)tx).AddQuarantineAsync(
                new QuarantineEntry { QuarantineId = "q-future", Consumer = "inventory", Reason = "x", Envelope = "{\"v\":2}"u8.ToArray(), Payload = new byte[] { 1 } }, Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(ReplayOutcome.Unreadable, await s.Service.ReplayAsync("q-future", "operator", Ct));
        Assert.True(await s.Service.DiscardAsync("q-future", "operator", ct: Ct));
    }

    [Fact]
    public async Task Listing_filters_by_consumer_reason_and_status()
    {
        await using var s = Create();
        await s.DeliverAsync("BAD");
        await s.DeliverAsync("BAD");
        var first = (await s.Service.ListAsync(ct: Ct))[0].Entry.QuarantineId;
        await s.Service.DiscardAsync(first, "operator", ct: Ct);

        Assert.Single(await s.Service.ListAsync(ct: Ct));
        Assert.Equal(2, (await s.Service.ListAsync(new QuarantineQuery { Status = null }, Ct)).Count);
        Assert.Single(await s.Service.ListAsync(new QuarantineQuery { Status = QuarantineStatus.Discarded, Reason = "bad-sku" }, Ct));
        Assert.Empty(await s.Service.ListAsync(new QuarantineQuery { Consumer = "other" }, Ct));
    }

    [Fact]
    public async Task A_store_without_quarantine_support_says_so()
    {
        await using var shop = new ShopHarness();
        var store = new QuarantineConsumerTests.QuarantineWrapperStore(shop.InnerStore) { Support = false };
        var service = new QuarantineService(store, _ => null, new MessagingTelemetry(shop.Meters));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ListAsync(ct: Ct));

        Assert.Contains("does not support quarantine", error.Message, StringComparison.Ordinal);
        Assert.Contains("in-memory, PostgreSQL and EF Core stores", error.Message, StringComparison.Ordinal);
    }
}
