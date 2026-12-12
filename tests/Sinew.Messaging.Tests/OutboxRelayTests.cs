using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.Tests;

public class OutboxRelayTests
{
    private static OrderPlaced Order(Guid? id = null) => new(id ?? Guid.NewGuid(), "SKU-1", 1);

    [Fact]
    public async Task RunOnce_sends_committed_rows_with_the_stored_bytes_and_headers()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var staged = Shop(shop, out var serialized);
        var id = await shop.StageAsync(staged);

        var result = await shop.CreateRelay().RunOnceAsync(TestContext.Current.CancellationToken);

        var delivered = await sink.NextAsync();
        Assert.Equal(1, result.Sent);
        Assert.Equal(id, CollectingSink.IdOf(delivered));
        Assert.True(CloudEventsHeaders.TryRead(delivered.Headers, out var header, out var error), error);
        Assert.Equal(id, header.Id);
        Assert.Equal(Contracts.OrderPlacedName, header.Contract.Name);
        Assert.Equal(serialized.Payload.Length, delivered.Payload.Length);
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.sent"));
    }

    [Fact]
    public async Task RunOnce_sends_a_sent_row_only_once()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await shop.StageAsync(Order());
        var relay = shop.CreateRelay();

        await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var second = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();

        Assert.Equal(0, second.Sent);
        Assert.Single(sink.Deliveries);
    }

    [Fact]
    public async Task RunOnce_does_not_send_rows_of_a_rolled_back_transaction()
    {
        await using var shop = new ShopHarness();
        await using (var tx = await shop.Store.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await shop.Stager.StageAsync(tx, Order(), null, TestContext.Current.CancellationToken);
        }

        var result = await shop.CreateRelay().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Sent);
    }

    [Fact]
    public async Task RunOnce_does_not_send_a_row_before_it_is_due()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order(), new StageOptions { DeliverAt = shop.Time.GetUtcNow().AddMinutes(5) });
        var relay = shop.CreateRelay();

        var early = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        var due = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();

        Assert.Equal(0, early.Sent);
        Assert.Equal(1, due.Sent);
        Assert.Equal(id, CollectingSink.IdOf(delivered));
    }

    [Fact]
    public async Task RunOnce_when_the_transport_throws_releases_the_rows_and_backs_off_then_resends_the_same_id()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order());
        var failures = 2;
        shop.Transport.BeforeSend = _ => failures-- > 0 ? new InvalidOperationException("broker unavailable") : null;
        var relay = shop.CreateRelay(configure: o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(1);
            o.BackoffMax = TimeSpan.FromSeconds(8);
            o.Jitter = () => 1.0;
        });

        var first = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var gated = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var stillGated = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromSeconds(2));
        var third = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();

        Assert.Equal(1, first.Released);
        Assert.Equal(0, gated.Released + gated.Sent);
        Assert.Equal(1, second.Released);
        Assert.Equal(0, stillGated.Released + stillGated.Sent);
        Assert.Equal(1, third.Sent);
        Assert.Equal(id, CollectingSink.IdOf(delivered));
        Assert.Single(sink.Deliveries);
    }

    [Fact]
    public async Task RunOnce_after_a_successful_send_resets_the_backoff()
    {
        await using var shop = new ShopHarness();
        await shop.ListenAsync("orders");
        await shop.StageAsync(Order());
        var fail = true;
        shop.Transport.BeforeSend = _ => fail ? new InvalidOperationException("down") : null;
        var relay = shop.CreateRelay(configure: o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(1);
            o.Jitter = () => 1.0;
        });
        await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        fail = false;
        shop.Time.Advance(TimeSpan.FromSeconds(1));
        await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        await shop.StageAsync(Order());
        fail = true;

        var failedAgain = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromSeconds(1));
        fail = false;
        var resumed = await relay.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, failedAgain.Released);
        Assert.Equal(1, resumed.Sent);
    }

    [Fact]
    public async Task RunOnce_on_a_partial_batch_failure_marks_accepted_rows_and_keeps_per_key_order()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var keyA1 = await shop.StageAsync(Order(), new StageOptions { OrderingKey = "A" });
        var keyB = await shop.StageAsync(Order(), new StageOptions { OrderingKey = "B" });
        var keyA2 = await shop.StageAsync(Order(), new StageOptions { OrderingKey = "A" });
        var rejectFirst = true;
        shop.Transport.BeforeSend = batch =>
        {
            if (!rejectFirst)
            {
                return null;
            }

            rejectFirst = false;
            return new SendBatchException([0], new InvalidOperationException("partition unavailable"));
        };
        var relay = shop.CreateRelay(configure: o => o.Jitter = () => 0.0);

        var first = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        var delivered = await sink.NextAsync();
        await sink.NextAsync();

        Assert.Equal(0, first.Sent);
        Assert.Equal(3, second.Sent);
        Assert.Equal(3, sink.Ids.Count);
        Assert.Equal(new[] { keyA1, keyB, keyA2 }.Order(), sink.Ids.Order());
        Assert.True(sink.Ids.ToList().IndexOf(keyA1) < sink.Ids.ToList().IndexOf(keyA2));
        Assert.NotEqual(string.Empty, CollectingSink.IdOf(delivered));
    }

    [Fact]
    public async Task RunOnce_logs_an_error_when_a_sender_accepted_a_message_after_one_it_failed()
    {
        await using var shop = new ShopHarness();
        using var logs = new LogCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        for (var i = 0; i < 3; i++)
        {
            await shop.StageAsync(Order(), new StageOptions { OrderingKey = "A" });
        }

        shop.Transport.BeforeSend = batch => batch.Length == 3 ? new SendBatchException([0], new InvalidOperationException("partition unavailable")) : null;
        var relay = new OutboxRelay(shop.Store, shop.Transport, shop.Time, new RelayOptions { Instance = "relay-a" }, logger: factory.CreateLogger<OutboxRelay>());

        var result = await relay.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal((0, 3), (result.Sent, result.Released));
        var line = Assert.Single(logs.With(104));
        Assert.Equal(LogLevel.Error, line.Level);
    }

    [Fact]
    public async Task RunOnce_abandons_a_send_that_outlasts_half_the_lease_and_releases_its_rows()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order());
        var hang = true;
        shop.Transport.DuringSend = async (_, token) =>
        {
            if (hang)
            {
                hang = false;
                shop.Time.Advance(TimeSpan.FromSeconds(16));
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        var relay = shop.CreateRelay(configure: o =>
        {
            o.LeaseTtl = TimeSpan.FromSeconds(30);
            o.Jitter = () => 0.0;
        });

        var first = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();

        Assert.Equal((0, 1, 0), (first.Sent, first.Released, first.LeasesLost));
        Assert.Equal(1, second.Sent);
        Assert.Equal([id], sink.Ids);
    }

    [Fact]
    public async Task RunOnce_renews_the_lease_before_each_destination_and_stops_when_another_relay_took_it()
    {
        await using var shop = new ShopHarness();
        var orders = await shop.ListenAsync("orders");
        var inventory = await shop.ListenAsync("inventory");
        var order = await shop.StageAsync(Order());
        var stock = await shop.StageAsync(new ReserveStock(Guid.NewGuid(), "SKU-1", 1));
        var slow = shop.CreateRelay("relay-a", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        var takeover = shop.CreateRelay("relay-b", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        shop.Transport.AfterSend = async batch =>
        {
            if (batch.Span[0].Type == Contracts.OrderPlacedName)
            {
                shop.Time.Advance(TimeSpan.FromSeconds(31));
                Assert.NotNull(await shop.Store.Leases.TryAcquireAsync("relay:0", "relay-b", TimeSpan.FromSeconds(30), CancellationToken.None));
            }
        };

        var result = await slow.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Transport.AfterSend = null;
        shop.Time.Advance(TimeSpan.FromSeconds(31));
        var next = await takeover.RunOnceAsync(TestContext.Current.CancellationToken);
        await orders.NextAsync();
        await inventory.NextAsync();

        // The slow relay sent and marked the first destination's row, then found its lease gone and left the second to the new owner.
        Assert.Equal((1, 1), (result.Sent, result.LeasesLost));
        Assert.Equal(1, next.Sent);
        Assert.Equal([order], orders.Ids);
        Assert.Equal([stock], inventory.Ids);
    }

    [Fact]
    public async Task RunOnce_when_two_tenants_staged_the_same_message_id_settles_each_row_on_its_own()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await shop.StageAsync(Order(), new StageOptions { MessageId = "ORD-1", Tenant = "seller-1" });
        await shop.StageAsync(Order(), new StageOptions { MessageId = "ORD-1", Tenant = "seller-2" });
        var rejectSecond = true;
        shop.Transport.BeforeSend = batch =>
        {
            if (!rejectSecond)
            {
                return null;
            }

            rejectSecond = false;
            return new SendBatchException([1], new InvalidOperationException("partition unavailable"));
        };
        var relay = shop.CreateRelay(configure: o => o.Jitter = () => 0.0);

        var first = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();

        // The test sender delivers nothing from a failed batch, so the sink sees only the resent row of the second tenant.
        Assert.Equal((1, 1, 0), (first.Sent, first.Released, first.LeasesLost));
        Assert.Equal((1, 0, 0), (second.Sent, second.Released, second.LeasesLost));
        Assert.Equal(["ORD-1"], sink.Ids);
    }

    [Fact]
    public async Task RunOnce_when_the_relay_crashes_after_sending_a_new_owner_resends_the_same_message_id_after_the_lease_expires()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order());
        var crashing = shop.CreateRelay("relay-a", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        shop.Store.CrashOnNextMark = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await crashing.RunOnceAsync(TestContext.Current.CancellationToken));
        await sink.NextAsync();
        var survivor = shop.CreateRelay("relay-b", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        var whileLeased = await survivor.RunOnceAsync(TestContext.Current.CancellationToken);
        shop.Time.Advance(TimeSpan.FromSeconds(31));
        var afterExpiry = await survivor.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();

        Assert.Equal(0, whileLeased.Sent);
        Assert.Equal(1, afterExpiry.Sent);
        Assert.Equal(new[] { id, id }, sink.Ids);
    }

    [Fact]
    public async Task RunOnce_after_a_store_failure_following_the_claim_resends_the_stranded_row_before_a_later_row_of_its_key()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var first = await shop.StageAsync(Order(), new StageOptions { OrderingKey = "k" });
        var second = await shop.StageAsync(Order(), new StageOptions { OrderingKey = "k" });
        var relay = shop.CreateRelay(configure: o => o.BatchSize = 1);
        var failures = 0;
        shop.Transport.BeforeSend = _ => failures++ == 0 ? new InvalidOperationException("broker unavailable") : null;
        shop.Store.FailNextRelease = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.RunOnceAsync(TestContext.Current.CancellationToken));
        for (var cycle = 0; cycle < 4; cycle++)
        {
            await relay.RunOnceAsync(TestContext.Current.CancellationToken);
            shop.Time.Advance(TimeSpan.FromSeconds(31));
        }

        await sink.NextAsync(2);

        Assert.Equal([first, second], sink.Ids);
    }

    [Fact]
    public async Task RunOnce_after_a_store_failure_following_the_claim_does_not_claim_the_shard_again_until_the_claim_lapses()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await shop.StageAsync(Order(), new StageOptions { OrderingKey = "k" });
        await shop.StageAsync(Order(), new StageOptions { OrderingKey = "k" });
        var relay = shop.CreateRelay(configure: o => o.BatchSize = 1);
        shop.Store.CrashOnNextMark = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.RunOnceAsync(TestContext.Current.CancellationToken));
        var whileClaimed = await relay.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync();

        Assert.Equal(0, whileClaimed.Sent);
        Assert.Single(sink.Deliveries);
    }

    [Fact]
    public async Task RunOnce_by_two_relays_at_once_sends_each_message_exactly_once()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var ids = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            ids.Add(await shop.StageAsync(Order()));
        }

        var relays = new[] { shop.CreateRelay("relay-a", o => o.BatchSize = 7), shop.CreateRelay("relay-b", o => o.BatchSize = 7) };
        var sent = 0;
        await Task.WhenAll(relays.Select(relay => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var result = await relay.RunOnceAsync(CancellationToken.None);
                Interlocked.Add(ref sent, result.Sent);
            }
        }, TestContext.Current.CancellationToken)));
        await sink.NextAsync(60);

        Assert.Equal(60, sent);
        Assert.Equal(ids.Order(), sink.Ids.Order());
        Assert.Equal(60, sink.Ids.Distinct().Count());
    }

    [Fact]
    public async Task RunOnce_when_the_lease_is_lost_between_send_and_mark_counts_it_and_the_new_owner_wins()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order());
        var slow = shop.CreateRelay("relay-a", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        var takeover = shop.CreateRelay("relay-b", o => o.LeaseTtl = TimeSpan.FromSeconds(30));
        var injected = false;
        shop.Transport.AfterSend = async _ =>
        {
            if (injected)
            {
                return;
            }

            injected = true;
            shop.Time.Advance(TimeSpan.FromSeconds(31));
            await takeover.RunOnceAsync(CancellationToken.None);
        };

        var result = await slow.RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync(2);

        Assert.Equal(1, result.LeasesLost);
        Assert.Equal(0, result.Sent);
        Assert.Equal(new[] { id, id }, sink.Ids);
        Assert.Equal(1, shop.Measure.Sum("sinew.relay.lease.lost"));
    }

    [Fact]
    public async Task RunOnce_sends_every_shard_and_keeps_per_key_order()
    {
        await using var shop = new ShopHarness(shards: 4);
        var sink = await shop.ListenAsync("orders");
        var expected = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            expected.Add(await shop.StageAsync(Order(), new StageOptions { OrderingKey = "key-" + (i % 5) }));
        }

        var result = await shop.CreateRelay().RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.NextAsync(40);

        Assert.Equal(40, result.Sent);
        for (var key = 0; key < 5; key++)
        {
            var staged = expected.Where((_, i) => i % 5 == key).ToList();
            var received = sink.Ids.Where(staged.Contains).ToList();
            Assert.Equal(staged, received);
        }
    }

    [Fact]
    public async Task RunOnce_when_already_cancelled_throws_and_claims_nothing()
    {
        await using var shop = new ShopHarness();
        await shop.StageAsync(Order());
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await shop.CreateRelay().RunOnceAsync(cancelled.Token));

        var later = await shop.CreateRelay("relay-b").RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, later.Sent);
    }

    [Fact]
    public async Task RunOnce_when_cancelled_during_the_send_releases_the_claimed_rows()
    {
        await using var shop = new ShopHarness();
        await shop.StageAsync(Order());
        using var cancel = new CancellationTokenSource();
        shop.Transport.BeforeSend = _ =>
        {
            cancel.Cancel();
            return new OperationCanceledException(cancel.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await shop.CreateRelay().RunOnceAsync(cancel.Token));

        shop.Transport.BeforeSend = null;
        var next = await shop.CreateRelay("relay-a").RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, next.Sent);
    }

    [Fact]
    public async Task RunAsync_polls_until_cancelled_and_sends_rows_staged_while_running()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        using var stop = new CancellationTokenSource();
        var relay = shop.CreateRelay(configure: o =>
        {
            o.ActivePollInterval = TimeSpan.FromMilliseconds(50);
            o.IdlePollInterval = TimeSpan.FromSeconds(1);
        });
        var running = relay.RunAsync(stop.Token);

        await shop.StageAsync(Order());
        var next = sink.NextAsync();
        while (!next.IsCompleted)
        {
            // The loop waits on the fake clock, so keep moving it until the row arrives; NextAsync fails after 30 real seconds.
            shop.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await next;
        await stop.CancelAsync();
        await running;
        Assert.Single(sink.Deliveries);
    }

    [Fact]
    public async Task RunAsync_when_a_lease_release_fails_at_shutdown_still_releases_the_other_shards_and_completes_without_throwing()
    {
        await using var shop = new ShopHarness(shards: 2);
        var leases = new ScriptedLeaseStore(shop.InnerStore.Leases) { OnRelease = (lease, _) => lease.Resource == "relay:0" ? throw new InvalidOperationException("store down") : default };
        shop.Store.LeasesOverride = leases;
        using var stop = new CancellationTokenSource();
        var relay = shop.CreateRelay();
        var running = relay.RunAsync(stop.Token);
        while (relay.GetStatus().LeasesHeld < 2)
        {
            await Task.Yield();
        }

        await stop.CancelAsync();
        await running;

        Assert.Equal(["relay:0", "relay:1"], leases.Released);
    }

    [Fact]
    public async Task RunAsync_when_a_lease_release_hangs_at_shutdown_gives_up_after_a_bounded_wait()
    {
        await using var shop = new ShopHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases = new ScriptedLeaseStore(shop.InnerStore.Leases)
        {
            OnRelease = async (_, _) =>
            {
                entered.TrySetResult();
                await new TaskCompletionSource().Task;
            },
        };
        shop.Store.LeasesOverride = leases;
        using var stop = new CancellationTokenSource();
        var relay = shop.CreateRelay();
        var running = relay.RunAsync(stop.Token);
        while (relay.GetStatus().LeasesHeld < 1)
        {
            await Task.Yield();
        }

        await stop.CancelAsync();
        await entered.Task;
        shop.Time.Advance(TimeSpan.FromMinutes(1));

        await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 200)]
    [InlineData(3, 400)]
    [InlineData(10, 30000)]
    public void BackoffPolicy_doubles_up_to_the_maximum(int failures, int expectedMilliseconds)
    {
        var policy = new BackoffPolicy(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), () => 1.0);

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), policy.DelayAfter(failures));
    }

    [Fact]
    public void BackoffPolicy_jitter_spreads_the_delay_between_half_and_the_full_value()
    {
        var low = new BackoffPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), () => 0.0).DelayAfter(1);
        var high = new BackoffPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), () => 1.0).DelayAfter(1);

        Assert.Equal(TimeSpan.FromMilliseconds(500), low);
        Assert.Equal(TimeSpan.FromSeconds(1), high);
    }

    private static OrderPlaced Shop(ShopHarness shop, out SerializedMessage serialized)
    {
        var message = Order();
        serialized = shop.Serializer.Serialize(message);
        return message;
    }
}
