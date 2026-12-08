using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;

namespace Sinew.Messaging.Tests.Ordering;

/// <summary>
/// The relay's order guarantee, checked under random failure: the first time each message reaches the broker, the messages of one
/// ordering key arrive in the order they were committed, whatever failed in between, and none is lost. Repeats (the relay is
/// at-least-once) are allowed and ignored. Seeds are fixed so a failure reproduces.
/// </summary>
[Trait("Category", "Property")]
public class RelayOrderingPropertyTests
{
    private const string Seed = "5q3VtR7mK2Aw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string?[] Tenants = [null, "t1"];

    private static readonly string[] Keys = ["k0", "k1", "k2", "k3", "k4"];

    /// <summary>What the broker does with one batch the relay sends.</summary>
    private enum Fault
    {
        None,

        /// <summary>The send throws before the broker took anything.</summary>
        ThrowBeforeSend,

        /// <summary>The broker takes the first part of the batch and reports the rest as failed.</summary>
        PartialAccept,

        /// <summary>The broker takes the batch and the relay never learns it: the send throws afterwards.</summary>
        ThrowAfterSend,

        /// <summary>The broker takes the batch and the relay crashes before it marks the rows sent.</summary>
        CrashBeforeMark,
    }

    private sealed record Scenario(int Shards, (int Tenant, int Key)[] Messages, (Fault Fault, int Cut)[] Faults, bool SwitchInstances, int BatchSize);

    private static readonly Gen<Scenario> Scenarios = Gen.Select(
        Gen.Int[1, 4],
        Gen.Select(Gen.Int[0, Tenants.Length - 1], Gen.Int[0, Keys.Length - 1]).Array[3, 30],
        Gen.Select(Gen.Int[0, 4].Select(i => (Fault)i), Gen.Int[0, 29]).Array[0, 25],
        Gen.Bool,
        Gen.Int[1, 8],
        (shards, messages, faults, switchInstances, batchSize) => new Scenario(shards, messages, faults, switchInstances, batchSize));

    /// <summary>Wraps the broker and applies the scenario's faults to the batches the relay sends, one fault per send.</summary>
    private sealed class ScriptedTransport(ITransport inner, (Fault Fault, int Cut)[] script, ShopHarness shop) : ITransport
    {
        private int _next;

        public int Shards { get; init; } = 1;

        public List<(int Shard, string Tenant, string Key)> Seen { get; } = [];

        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) =>
            new ScriptedSender(await inner.CreateSenderAsync(route, ct), this, shop);

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
            inner.CreateReceiverAsync(subscription, sink, ct);

        public ValueTask DisposeAsync() => default;

        private (Fault Fault, int Cut) Next() => _next < script.Length ? script[_next++] : (Fault.None, 0);

        private sealed class ScriptedSender(ITransportSender inner, ScriptedTransport owner, ShopHarness shop) : ITransportSender
        {
            public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
            {
                // Every batch the relay builds comes from one shard's claim; a key that shows up under two shards is a mapping bug.
                foreach (var envelope in batch.Span)
                {
                    owner.Seen.Add((MessageStager.ShardOf(envelope.Tenant, envelope.OrderingKey ?? envelope.MessageId, owner.Shards), envelope.Tenant ?? string.Empty, envelope.OrderingKey ?? string.Empty));
                }

                var (fault, cut) = owner.Next();
                var accepted = Math.Min(cut, batch.Length - 1);
                switch (fault)
                {
                    case Fault.ThrowBeforeSend:
                        throw new InvalidOperationException("broker unavailable");
                    case Fault.PartialAccept when batch.Length > 1:
                        await inner.SendBatchAsync(batch[..accepted], ct);
                        throw new SendBatchException(Enumerable.Range(accepted, batch.Length - accepted).ToArray(), new InvalidOperationException("throttled"));
                    case Fault.ThrowAfterSend:
                        await inner.SendBatchAsync(batch, ct);
                        throw new InvalidOperationException("connection dropped after the broker accepted the batch");
                    case Fault.CrashBeforeMark:
                        await inner.SendBatchAsync(batch, ct);
                        shop.Store.CrashOnNextMark = true;
                        return;
                    default:
                        await inner.SendBatchAsync(batch, ct);
                        return;
                }
            }
        }
    }

    [Fact]
    public async Task The_first_delivery_of_each_ordering_key_follows_the_commit_order_whatever_fails_in_between()
    {
        await Scenarios.SampleAsync(
            async scenario =>
            {
                await using var shop = new ShopHarness(shards: scenario.Shards);
                var sink = await shop.ListenAsync("orders");
                var scripted = new ScriptedTransport(shop.Broker, scenario.Faults, shop) { Shards = scenario.Shards };
                var relays = new[]
                {
                    shop.CreateRelay("relay-a", o => o.BatchSize = scenario.BatchSize, scripted),
                    shop.CreateRelay("relay-b", o => o.BatchSize = scenario.BatchSize, scripted),
                };

                var expected = new Dictionary<(string, string), List<string>>();
                foreach (var (tenant, key) in scenario.Messages)
                {
                    var tenantName = Tenants[tenant];
                    var id = await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU", 1), new StageOptions { Tenant = tenantName, OrderingKey = Keys[key] });
                    if (!expected.TryGetValue((tenantName ?? string.Empty, Keys[key]), out var list))
                    {
                        list = [];
                        expected[(tenantName ?? string.Empty, Keys[key])] = list;
                    }

                    list.Add(id);
                }

                var marked = 0;
                for (var cycle = 0; cycle < 400 && marked < scenario.Messages.Length; cycle++)
                {
                    var relay = scenario.SwitchInstances ? relays[cycle % 2] : relays[0];
                    try
                    {
                        marked += (await relay.RunOnceAsync(Ct)).Sent;
                    }
                    catch (InvalidOperationException)
                    {
                        // The injected crash before the mark: the rows stay claimed until the lease runs out, as after a real crash.
                    }

                    // Past the lease TTL and the largest backoff, so the next cycle may take over a shard from the other instance.
                    shop.Time.Advance(TimeSpan.FromSeconds(31));
                }

                // The receiver runs on its own thread; the relay has marked every row, so every message is in the queue and will arrive.
                var guard = System.Diagnostics.Stopwatch.StartNew();
                while (sink.Deliveries.Select(CollectingSink.IdOf).Distinct().Count() < scenario.Messages.Length)
                {
                    Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), "Not every message reached the receiver.");
                    await Task.Delay(1, Ct);
                }

                var firstSeen = new HashSet<string>(StringComparer.Ordinal);
                var actual = new Dictionary<(string, string), List<string>>();
                foreach (var delivery in sink.Deliveries)
                {
                    Assert.True(CloudEventsHeaders.TryRead(delivery.Headers, out var header, out _));
                    if (!firstSeen.Add(header.Id))
                    {
                        continue;
                    }

                    var identity = (header.Tenant ?? string.Empty, header.OrderingKey ?? string.Empty);
                    if (!actual.TryGetValue(identity, out var list))
                    {
                        list = [];
                        actual[identity] = list;
                    }

                    list.Add(header.Id);
                }

                // Nothing lost.
                Assert.Equal(expected.Values.Sum(v => v.Count), firstSeen.Count);
                foreach (var (identity, ids) in expected)
                {
                    Assert.Equal(ids, actual[identity]);
                }

                // A key is only ever sent from one shard.
                foreach (var group in scripted.Seen.GroupBy(s => (s.Tenant, s.Key)))
                {
                    Assert.Single(group.Select(s => s.Shard).Distinct());
                }
            },
            seed: Seed,
            iter: 120);
    }

    [Fact]
    public void An_ordering_key_maps_to_one_shard_in_range_every_time()
    {
        Gen.Select(Gen.String[Gen.Char.AlphaNumeric, 0, 12].Null(), Gen.String[Gen.Char.AlphaNumeric, 1, 24], Gen.Int[1, 64]).Sample(
            (tenant, key, shards) =>
            {
                var shard = MessageStager.ShardOf(tenant, key, shards);

                Assert.InRange(shard, 0, shards - 1);
                Assert.Equal(shard, MessageStager.ShardOf(tenant, key, shards));
            },
            seed: Seed,
            iter: 1000);
    }

    [Fact]
    public async Task A_staged_row_carries_the_shard_of_its_ordering_key_and_the_same_key_always_lands_in_one_shard()
    {
        await using var shop = new ShopHarness(shards: 8);
        var ids = new List<string>();
        foreach (var i in Enumerable.Range(0, 6))
        {
            ids.Add(await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU", i), new StageOptions { Tenant = "t1", OrderingKey = "order-77" }));
        }

        var sink = await shop.ListenAsync("orders");
        var scripted = new ScriptedTransport(shop.Broker, [], shop) { Shards = 8 };
        await shop.CreateRelay(transport: scripted).RunOnceAsync(Ct);
        await sink.NextAsync(6);

        Assert.Equal(ids, sink.Ids);
        Assert.Single(scripted.Seen.Select(s => s.Shard).Distinct());
        Assert.Equal(MessageStager.ShardOf("t1", "order-77", 8), scripted.Seen[0].Shard);
    }

    [Fact]
    public async Task A_message_scheduled_for_later_does_not_hold_back_a_later_staged_message_of_its_key_that_is_due_sooner()
    {
        // Documented limit: the relay sends what is due, so scheduling is not ordering. Do not schedule messages of a key that must stay in order.
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var later = await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU", 1), new StageOptions { OrderingKey = "k", DeliverAt = shop.Time.GetUtcNow().AddMinutes(10) });
        var sooner = await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU", 2), new StageOptions { OrderingKey = "k", DeliverAt = shop.Time.GetUtcNow().AddMinutes(1) });
        var relay = shop.CreateRelay();

        shop.Time.Advance(TimeSpan.FromMinutes(2));
        await relay.RunOnceAsync(Ct);
        shop.Time.Advance(TimeSpan.FromMinutes(9));
        await relay.RunOnceAsync(Ct);
        await sink.NextAsync(2);

        Assert.Equal([sooner, later], sink.Ids);
    }
}
