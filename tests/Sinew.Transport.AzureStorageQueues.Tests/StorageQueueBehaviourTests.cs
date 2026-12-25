using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// What is specific to Storage Queues, against Azurite. Waits for the broker's own clock (visibility timeout) are real time and
/// short; every other wait is on a channel with a 30 second guard.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StorageQueueBehaviourTests(AzuriteFixture azurite)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Cap = TimeSpan.FromDays(7);

    private static byte[] PayloadFillingFrame(int headerBytes) => new byte[MessageFrame.MaxFrameBytes - headerBytes];

    private async Task<long> CountAsync(string queue) =>
        (await azurite.RawQueue(queue).GetPropertiesAsync(Ct)).Value.ApproximateMessagesCount;

    [Fact]
    public async Task A_message_that_exactly_fills_the_largest_frame_is_accepted_by_the_service()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var id = StorageQueueHarness.NewId();
        var probe = StorageQueueHarness.Envelope(id, []);
        var overhead = MessageFrame.Encode(probe.Headers, []).Length;
        var payload = PayloadFillingFrame(overhead);
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(id, payload));
        var received = await listener.NextAsync();

        Assert.Equal(payload.Length, received.Payload.Length);
    }

    [Fact]
    public async Task A_message_one_byte_over_the_limit_is_refused_with_a_message_that_names_claim_check_and_nothing_is_enqueued()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var probe = StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), []);
        var payload = new byte[MessageFrame.MaxFrameBytes - MessageFrame.Encode(probe.Headers, []).Length + 1];

        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), payload)));

        Assert.Equal([0], error.FailedIndexes);
        Assert.Contains("claim check", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("49152", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task An_oversize_message_in_a_batch_sends_the_messages_before_it_and_reports_it_and_the_rest_as_failed()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var ids = Enumerable.Range(0, 3).Select(_ => StorageQueueHarness.NewId()).ToArray();
        var listener = await harness.ListenAsync(queue);

        var error = await Assert.ThrowsAsync<SendBatchException>(async () => await harness.SendAsync(
            queue,
            StorageQueueHarness.Envelope(ids[0]),
            StorageQueueHarness.Envelope(ids[1], new byte[MessageFrame.MaxFrameBytes]),
            StorageQueueHarness.Envelope(ids[2])));

        var first = await listener.NextAsync();
        Assert.Equal([1, 2], error.FailedIndexes);
        Assert.Equal(ids[0], StorageQueueHarness.IdOf(first));
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task A_delayed_message_is_not_visible_before_its_time_and_arrives_after_it()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var delayed = StorageQueueHarness.NewId();
        var immediate = StorageQueueHarness.NewId();
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(
            queue,
            StorageQueueHarness.Envelope(delayed, deliverAt: DateTimeOffset.UtcNow.AddSeconds(3)),
            StorageQueueHarness.Envelope(immediate));

        Assert.Equal(immediate, StorageQueueHarness.IdOf(await listener.NextAsync()));
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(1)), "The delayed message arrived early.");
        Assert.Equal(delayed, StorageQueueHarness.IdOf(await listener.NextAsync()));
    }

    [Fact]
    public async Task A_delivery_time_in_the_past_is_sent_at_once()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), deliverAt: DateTimeOffset.UtcNow.AddMinutes(-5)));

        await listener.NextAsync();
    }

    [Fact]
    public async Task A_delay_of_exactly_the_7_day_cap_is_accepted()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), deliverAt: DateTimeOffset.UtcNow + Cap));

        Assert.Equal(1, await CountAsync(queue));
    }

    [Fact]
    public async Task A_delay_beyond_the_cap_is_refused_and_says_the_store_keeps_the_schedule()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();

        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), deliverAt: DateTimeOffset.UtcNow + Cap + TimeSpan.FromMinutes(1))));

        Assert.Equal([0], error.FailedIndexes);
        Assert.Contains("7 days", error.Message, StringComparison.Ordinal);
        Assert.Contains("store", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task A_sent_message_never_expires_in_the_queue()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        var peeked = (await azurite.RawQueue(queue).PeekMessagesAsync(1, Ct)).Value.Single();

        // The service default is 7 days, after which a message silently disappears. The adapter asks for no expiry.
        Assert.True(peeked.ExpiresOn > DateTimeOffset.UtcNow.AddYears(100), $"Expires on {peeked.ExpiresOn}.");
    }

    [Fact]
    public async Task A_message_left_unsettled_by_a_stopped_receiver_is_redelivered_after_the_visibility_timeout_with_a_higher_count()
    {
        await using var crashed = new StorageQueueHarness(azurite);
        await using var survivor = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var id = StorageQueueHarness.NewId();
        var first = await crashed.ListenAsync(queue, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await crashed.SendAsync(queue, StorageQueueHarness.Envelope(id));
        await first.NextAsync();

        // Stopping without returning the message models a receiver that died: nothing releases the lease.
        await first.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero, RetryUnfinished: false), Ct);
        var second = await survivor.ListenAsync(queue);
        var again = await second.NextAsync();

        Assert.Equal(id, StorageQueueHarness.IdOf(again));
        Assert.Equal(2, again.DeliveryCount);
    }

    [Fact]
    public async Task The_lease_is_renewed_while_a_handler_runs_longer_than_the_visibility_timeout_so_no_one_else_gets_the_message()
    {
        await using var harness = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(2));
        await using var competitor = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = await harness.ListenAsync(queue, async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await slow.NextAsync();

        // The competitor starts only now: started earlier it could win the first receive and the test would wait for nothing.
        var other = await competitor.ListenAsync(queue);

        // 2.5 visibility timeouts pass while the handler is still running.
        var stolen = await other.ReceivesWithinAsync(TimeSpan.FromSeconds(5));
        release.SetResult();

        Assert.False(stolen, "Another receiver got the message although the first was still handling it.");
        Assert.Single(slow.Deliveries);
    }

    [Fact]
    public async Task A_message_that_is_completed_after_a_long_handler_is_deleted()
    {
        await using var harness = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(2));
        var queue = AzuriteFixture.NewQueueName();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync(queue, async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await listener.NextAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct); // past one visibility timeout; only renewal kept the pop receipt valid

        release.SetResult();
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), Ct);

        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task The_handlers_token_is_cancelled_when_the_lease_is_lost()
    {
        await using var harness = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(2));
        var queue = AzuriteFixture.NewQueueName();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync(queue, async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await listener.NextAsync();

        // Clearing the queue removes the message, so the next renewal finds no message under that pop receipt.
        await azurite.RawQueue(queue).ClearMessagesAsync(Ct);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task A_host_settlement_after_the_lock_is_lost_is_counted_and_does_not_throw_and_drops_the_details()
    {
        var meters = new ScopedMeterFactory();
        long lost = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Name == "sinew.consumer.lease.lost")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref lost, value));
        listener.Start();
        await using var harness = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(30), meterFactory: meters);
        var queue = AzuriteFixture.NewQueueName();
        var queueListener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Deferred));
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        var delivered = await queueListener.NextAsync();

        // Clearing the queue removes the message, so the pop receipt the settlement uses is no longer known to the service.
        await azurite.RawQueue(queue).ClearMessagesAsync(Ct);
        await delivered.Received.SettleAsync(SettlementDecision.Reject("Late", "details the queue cannot store"), Ct);

        Assert.Equal(1, Interlocked.Read(ref lost));
    }

    [Fact]
    public async Task The_delivery_count_is_the_services_dequeue_count()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (env, _) => new ValueTask<SettlementDecision>(
            env.DeliveryCount < 3 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(1)) : SettlementDecision.Complete));

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        var seen = await listener.NextAsync(3);

        Assert.Equal([1, 2, 3], seen.Select(e => e.DeliveryCount));
    }

    [Fact]
    public async Task A_rejected_message_is_deleted_because_the_service_has_no_dead_letter_queue()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Reject("UnknownContract")));

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await listener.NextAsync();
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), Ct);

        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task Two_receivers_of_one_queue_share_the_messages_and_each_message_is_handled_once()
    {
        await using var one = new StorageQueueHarness(azurite);
        await using var two = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var a = await one.ListenAsync(queue, maxInFlight: 4);
        var b = await two.ListenAsync(queue, maxInFlight: 4);
        var ids = Enumerable.Range(0, 40).Select(_ => StorageQueueHarness.NewId()).ToArray();

        await one.SendAsync(queue, ids.Select(id => StorageQueueHarness.Envelope(id)).ToArray());
        while (a.Deliveries.Length + b.Deliveries.Length < ids.Length)
        {
            await (a.Deliveries.Length >= b.Deliveries.Length ? b : a).ReceivesWithinAsync(TimeSpan.FromMilliseconds(100));
        }

        var handled = a.Ids.Concat(b.Ids).ToArray();
        Assert.Equal(ids.Order(), handled.Order());
    }

    [Fact]
    public async Task No_more_than_max_in_flight_messages_are_handled_at_once()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync(queue, async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        }, maxInFlight: 2);

        await harness.SendAsync(queue, Enumerable.Range(0, 6).Select(_ => StorageQueueHarness.Envelope(StorageQueueHarness.NewId())).ToArray());
        await listener.NextAsync(2);
        var third = await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(1));
        release.SetResult();
        await listener.NextAsync(4);

        Assert.False(third, "A third message was handed to the handler while two were in flight.");
        Assert.Equal(2, listener.PeakConcurrency);
    }

    [Fact]
    public async Task A_deferred_message_is_completed_by_the_host_and_a_second_settlement_is_refused()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Deferred));
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        var held = await listener.NextAsync();

        await held.Received.CompleteAsync(Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await held.Received.CompleteAsync(Ct));
        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task Stopping_waits_for_a_handler_that_finishes_within_the_drain_time_and_settles_it()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync(queue, async (_, _) =>
        {
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), Ct);

        Assert.Equal(0, await CountAsync(queue));
    }

    [Fact]
    public async Task Unfinished_messages_go_back_to_the_queue_at_once_when_the_drain_time_runs_out()
    {
        // A visibility timeout of 30 seconds proves the message came back because stop released it, not because the lease ran out.
        await using var first = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(30));
        await using var second = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var stuck = await first.ListenAsync(queue, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await first.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await stuck.NextAsync();
        var other = await second.ListenAsync(queue);

        await stuck.Receiver.StopAsync(new DrainOptions(TimeSpan.FromMilliseconds(200), RetryUnfinished: true), Ct);
        var again = await other.NextAsync();

        Assert.Equal(2, again.DeliveryCount);
    }

    [Fact]
    public async Task A_message_that_is_not_a_sinew_frame_is_not_delivered_and_is_not_deleted()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var raw = azurite.RawQueue(queue);
        await raw.CreateIfNotExistsAsync(cancellationToken: Ct);
        await raw.SendMessageAsync("hello, not base64 and not a frame", cancellationToken: Ct);
        var good = StorageQueueHarness.NewId();
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(good));
        var received = await listener.NextAsync();

        Assert.Equal(good, StorageQueueHarness.IdOf(received));
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(1)));
        // Hidden for UndecodableMessageDelay, not destroyed: Storage Queues has no dead-letter queue to keep it in.
        Assert.Equal(1, await CountAsync(queue));
    }

    [Fact]
    public async Task A_valid_base64_message_that_is_not_a_frame_is_hidden_not_deleted()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var raw = azurite.RawQueue(queue);
        await raw.CreateIfNotExistsAsync(cancellationToken: Ct);
        await raw.SendMessageAsync(Convert.ToBase64String([9, 9, 9, 9, 9, 9]), cancellationToken: Ct);
        var listener = await harness.ListenAsync(queue);

        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, await CountAsync(queue));
    }

    [Fact]
    public async Task Creating_a_sender_or_receiver_creates_the_queue_and_doing_it_again_is_harmless()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();

        await harness.SenderAsync(queue);
        await harness.SenderAsync(queue);
        await harness.ListenAsync(queue);

        Assert.True((await azurite.RawQueue(queue).ExistsAsync(Ct)).Value);
    }

    [Fact]
    public async Task With_queue_creation_off_a_missing_queue_fails_at_startup_and_names_the_queue()
    {
        await using var harness = new StorageQueueHarness(azurite, o => o.CreateQueuesIfMissing = false);
        var queue = AzuriteFixture.NewQueueName();

        var sender = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.SenderAsync(queue));
        var receiver = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.ListenAsync(queue));

        Assert.Contains(queue, sender.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(AzureStorageQueuesOptions.CreateQueuesIfMissing), receiver.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_queue_creation_off_an_existing_queue_is_used()
    {
        await using var harness = new StorageQueueHarness(azurite, o => o.CreateQueuesIfMissing = false);
        var queue = AzuriteFixture.NewQueueName();
        await azurite.RawQueue(queue).CreateAsync(cancellationToken: Ct);
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));

        await listener.NextAsync();
    }

    [Fact]
    public async Task A_route_whose_shard_count_comes_from_the_outbox_relay_is_accepted()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();

        // OutboxRelay sets Shards to the outbox shard count on every route. That is not queue sharding and must not fail.
        await harness.Transport.CreateSenderAsync(new SenderDescriptor { Route = queue, Destination = queue, Shards = 4 }, Ct);
    }

    [Fact]
    public async Task The_ordering_key_travels_in_the_headers_but_is_not_enforced()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId(), orderingKey: "order-1"));
        var received = await listener.NextAsync();

        Assert.True(CloudEventsHeaders.TryRead(received.Headers, out var header, out _));
        Assert.Equal("order-1", header.OrderingKey);
    }

    [Fact]
    public async Task Disposing_a_started_receiver_returns_its_unfinished_message_for_redelivery()
    {
        await using var first = new StorageQueueHarness(azurite, o => o.VisibilityTimeout = TimeSpan.FromSeconds(30));
        await using var second = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var stuck = await first.ListenAsync(queue, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await first.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await stuck.NextAsync();
        var other = await second.ListenAsync(queue);

        await stuck.Receiver.DisposeAsync();

        Assert.Equal(2, (await other.NextAsync()).DeliveryCount);
    }

    [Fact]
    public async Task Disposing_after_a_stop_cancelled_during_the_drain_cancels_the_handler_and_returns_its_message()
    {
        // A visibility timeout of 30 minutes proves the message came back because dispose released it, not because the lease ran out.
        await using var first = new StorageQueueHarness(azurite, o =>
        {
            o.VisibilityTimeout = TimeSpan.FromMinutes(30);
            o.MaxLeaseRenewal = TimeSpan.FromHours(1);
        });
        await using var second = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        CancellationToken handlerToken = default;
        var stuck = await first.ListenAsync(queue, async (_, ct) =>
        {
            handlerToken = ct;
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await first.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await stuck.NextAsync();
        await CancelStopDuringDrainAsync(stuck.Receiver);

        await stuck.Receiver.DisposeAsync();

        Assert.True(handlerToken.IsCancellationRequested);
        var other = await second.ListenAsync(queue);
        Assert.Equal(2, (await other.NextAsync()).DeliveryCount);
    }

    [Fact]
    public async Task A_second_stop_after_a_cancelled_one_ends_as_soon_as_the_handler_does()
    {
        await using var harness = new StorageQueueHarness(azurite);
        var queue = AzuriteFixture.NewQueueName();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = await harness.ListenAsync(queue, async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        }, maxInFlight: 2);
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(StorageQueueHarness.NewId()));
        await listener.NextAsync();
        await CancelStopDuringDrainAsync(listener.Receiver);

        release.SetResult();
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(5)), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Equal(0, await CountAsync(queue));
    }

    private static async Task CancelStopDuringDrainAsync(IReceiver receiver)
    {
        using var shutdown = new CancellationTokenSource();
        var stopping = receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(5)), shutdown.Token).AsTask();

        // Nothing shows that the drain has begun to wait. Too short a delay weakens the test but cannot fail it.
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.False(stopping.IsCompleted);
        await shutdown.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }
}

/// <summary>A meter factory whose meters are scoped to it, so a listener sees only this test's measurements.</summary>
internal sealed class ScopedMeterFactory : IMeterFactory
{
    private readonly List<Meter> _meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        lock (_meters)
        {
            _meters.Add(meter);
        }

        return meter;
    }

    public void Dispose()
    {
        lock (_meters)
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}

