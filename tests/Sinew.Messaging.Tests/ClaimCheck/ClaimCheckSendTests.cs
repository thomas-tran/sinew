using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.ClaimChecks;

/// <summary>A payload the broker could not carry goes to the claim-check store, and the message carries a reference to it.</summary>
public class ClaimCheckSendTests
{
    private const string Header = "sinew-claimcheck";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderShipped Shipped(int carrierLength) => new(Guid.NewGuid(), new string('x', carrierLength));

    private static OutboxApp App(RecordingClaimCheckStore store, Action<ClaimCheckOptions>? configure = null, Action<SinewMessagingBuilder>? messaging = null) =>
        OutboxApp.Create(m =>
        {
            m.UseClaimCheck(_ => store, configure ?? (o => o.Threshold = 1024));
            messaging?.Invoke(m);
        });

    private static async Task<string> StageAsync(OutboxApp app, OrderShipped message)
    {
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        var id = await app.Stager.StageAsync(transaction, message, null, Ct);
        await transaction.CommitAsync(Ct);
        return id;
    }

    [Fact]
    public async Task A_payload_over_the_threshold_is_stored_under_its_hash_and_the_message_carries_only_the_reference()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store);
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(Shipped(5000), Ct);
        var result = await app.Relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync();
        var (name, payload) = Assert.Single(store.Payloads);
        Assert.Equal(1, result.Sent);
        Assert.Equal(0, delivered.Payload.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), name);
        Assert.Equal($"sha256:{name};{payload.Length}", delivered.Headers[Header]);
        Assert.Equal(1, app.Measure.Sum("sinew.claimcheck.payloads", "sinew.operation", "store"));
    }

    [Fact]
    public async Task A_payload_at_the_threshold_travels_in_the_message()
    {
        var store = new RecordingClaimCheckStore();
        var message = Shipped(5000);
        await using var probe = OutboxApp.Create();
        var size = probe.Serializer.Serialize(message).Payload.Length;
        await using var app = App(store, o => o.Threshold = size);
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(message, Ct);
        await app.Relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync();
        Assert.Equal(size, delivered.Payload.Length);
        Assert.DoesNotContain(Header, delivered.Headers.Keys);
        Assert.Empty(store.Payloads);
    }

    [Fact]
    public async Task Without_a_threshold_only_a_payload_the_transport_could_not_carry_is_stored()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store, _ => { });
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(Shipped(500 * 1024), Ct);
        await app.Dispatcher.PublishAsync(Shipped(1100 * 1024), Ct);
        var result = await app.Relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync(2);
        Assert.Equal(2, result.Sent);
        Assert.Single(store.Payloads);
        Assert.Equal([false, true], delivered.Select(d => d.Headers.ContainsKey(Header)));
    }

    [Fact]
    public async Task A_threshold_above_what_the_transport_carries_is_lowered_to_it()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store, o => o.Threshold = 100 * 1024 * 1024);
        await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(Shipped(1100 * 1024), Ct);

        Assert.Equal(1, (await app.Relay.RunOnceAsync(Ct)).Sent);
        Assert.Single(store.Payloads);
    }

    [Fact]
    public async Task A_batch_keeps_its_order_when_only_some_payloads_are_stored()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store);
        var sink = await app.ListenAsync("shipping");
        var ids = new string[20];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = await StageAsync(app, Shipped(i % 2 == 0 ? 5000 + i : 10));
        }

        await app.Relay.RunOnceAsync(Ct);

        await sink.NextAsync(ids.Length);
        Assert.Equal(ids, sink.Ids);
        Assert.Equal(10, store.Payloads.Count);
    }

    [Fact]
    public async Task A_store_that_is_down_sends_nothing_and_leaves_the_rows_for_the_next_cycle()
    {
        var store = new RecordingClaimCheckStore { Failure = new IOException("storage is down") };
        await using var app = App(store);
        var sink = await app.ListenAsync("shipping");
        var id = await StageAsync(app, Shipped(5000));

        var failed = await app.Relay.RunOnceAsync(Ct);
        store.Failure = null;
        app.Time.Advance(TimeSpan.FromMinutes(1));
        var retried = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal((0, 1), (failed.Sent, failed.Released));
        Assert.Equal(1, retried.Sent);
        Assert.Equal(id, CollectingSink.IdOf(await sink.NextAsync()));
        Assert.Single(sink.Deliveries);
        Assert.Equal(1, app.Measure.Sum("sinew.claimcheck.payloads", "sinew.outcome", "failed"));
    }

    [Fact]
    public async Task A_rolled_back_transaction_stores_no_payload()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store);

        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            await app.Stager.StageAsync(transaction, Shipped(5000), null, Ct);
        }

        await app.Relay.RunOnceAsync(Ct);

        Assert.Empty(store.Payloads);
    }

    [Fact]
    public async Task A_direct_publish_stores_a_large_payload_too()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store);
        var sink = await app.ListenAsync("shipping");

        await app.Services.GetRequiredService<IDirectPublisher>().PublishAsync(Shipped(5000), ct: Ct);

        Assert.Contains(Header, (await sink.NextAsync()).Headers.Keys);
        Assert.Single(store.Payloads);
    }

    [Fact]
    public async Task A_direct_publish_whose_payload_cannot_be_stored_throws_and_sends_nothing()
    {
        var store = new RecordingClaimCheckStore { Failure = new IOException("storage is down") };
        await using var app = App(store);
        var sink = await app.ListenAsync("shipping");

        await Assert.ThrowsAsync<IOException>(() => app.Services.GetRequiredService<IDirectPublisher>().PublishAsync(Shipped(5000), ct: Ct).AsTask());

        Assert.Empty(sink.Deliveries);
        Assert.Equal(1, app.Measure.Sum("sinew.direct.publish", "sinew.outcome", "failed"));
    }

    [Fact]
    public async Task An_excluded_destination_never_gets_a_reference_its_reader_could_not_follow()
    {
        var store = new RecordingClaimCheckStore();
        await using var app = App(store, o => { o.Threshold = 1024; o.Exclude("shipping"); });
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(Shipped(5000), Ct);
        await app.Relay.RunOnceAsync(Ct);

        Assert.True((await sink.NextAsync()).Payload.Length > 5000);
        Assert.Empty(store.Payloads);
    }

    [Fact]
    public void Excluding_a_destination_no_contract_uses_fails_at_registration()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => App(new RecordingClaimCheckStore(), o => o.Exclude("shiping")));

        Assert.Contains("shiping", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_claim_check_store_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => App(new RecordingClaimCheckStore(), messaging: m => m.UseClaimCheck(_ => new RecordingClaimCheckStore())));

        Assert.Contains("already", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_negative_threshold_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => App(new RecordingClaimCheckStore(), o => o.Threshold = -1));
}
