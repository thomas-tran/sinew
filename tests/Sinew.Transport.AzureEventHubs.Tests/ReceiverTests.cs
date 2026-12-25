using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Amqp;
using Azure.Messaging.EventHubs;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>How a receiver delivers, settles and checkpoints the events of its partitions.</summary>
public sealed class ReceiverTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task The_position_is_saved_at_the_checkpoint_interval_and_not_per_event()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        await harness.SendIdsAsync("k", "a", "b", "c");
        await listener.NextIdsAsync(3);
        Assert.Null(harness.Checkpoint());

        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 2);

        Assert.True(harness.Namespace.CheckpointAttempts <= 2, "The position was saved once per event.");
    }

    [Fact]
    public async Task A_partition_without_progress_is_not_saved_again()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 0);
        var saved = harness.Namespace.CheckpointAttempts;

        harness.Time.Advance(Tick);
        harness.Time.Advance(Tick);
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(1)), CancellationToken.None);

        Assert.Equal(saved, harness.Namespace.CheckpointAttempts);
    }

    [Fact]
    public async Task An_unsettled_event_holds_the_checkpoint_behind_it_while_later_events_complete()
    {
        await using var harness = new EventHubsHarness();
        var release = new TaskCompletionSource();
        var listener = await harness.ListenAsync(
            async (e, _) =>
            {
                if (e.NativeMessageId == "b")
                {
                    await release.Task;
                }

                return SettlementDecision.Complete;
            },
            maxInFlight: 4);
        await harness.SendIdsAsync("k", "a", "b", "c", "d");
        await listener.NextIdsAsync(4);

        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() is not null);
        Assert.Equal(0, harness.Checkpoint());

        release.SetResult();
        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 3);
    }

    [Fact]
    public async Task A_stopped_receiver_saves_its_position_so_the_next_one_continues_after_it()
    {
        await using var harness = new EventHubsHarness();
        var first = await harness.ListenAsync();
        await harness.SendIdsAsync("k", "a", "b");
        await first.NextIdsAsync(2);
        await EventHubsHarness.UntilAsync(() => first.Active == 0);

        await first.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal(1, harness.Checkpoint());

        await harness.SendIdsAsync("k", "c");
        var second = await harness.ListenAsync();
        Assert.Equal("c", (await second.NextAsync()).NativeMessageId);
    }

    [Fact]
    public async Task Stopping_waits_for_running_handlers_and_starts_no_new_ones()
    {
        await using var harness = new EventHubsHarness();
        var release = new TaskCompletionSource();
        var listener = await harness.ListenAsync(async (_, _) =>
        {
            await release.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendIdsAsync("k", "a", "b");
        await listener.NextAsync();

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(30)), CancellationToken.None).AsTask();
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        await stopping;

        Assert.Equal(["a"], listener.Ids);
        Assert.Equal(0, harness.Checkpoint());
    }

    [Fact]
    public async Task A_handler_that_outlives_the_drain_is_cancelled_and_its_event_goes_to_the_next_receiver()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None);
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);

        Assert.Null(harness.Checkpoint());
        Assert.Equal("a", (await (await harness.ListenAsync()).NextAsync()).NativeMessageId);
    }

    [Fact]
    public async Task A_stop_that_is_cancelled_still_cancels_the_handlers_and_gives_the_partitions_up()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromMinutes(1)), cancelled.Token));

        await EventHubsHarness.UntilAsync(() => listener.Active == 0);
        Assert.True(harness.Source.Stopped);
    }

    [Fact]
    public async Task A_client_that_fails_to_stop_does_not_fail_the_shutdown()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        harness.Source.FailStop = new EventHubsException(true, EventHubsHarness.Hub, "link closed");

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None);

        Assert.Contains(harness.Log.Entries, e => e.Id == 607);
    }

    [Fact]
    public async Task A_retry_waits_its_delay_without_holding_a_slot_and_comes_back_with_a_higher_delivery_count()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((e, _) => new(
            e.NativeMessageId == "a" && e.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromMinutes(1)) : SettlementDecision.Complete));
        await harness.SendIdsAsync("k", "a", "b");
        Assert.Equal(["a", "b"], await listener.NextIdsAsync(2));

        harness.Time.Advance(TimeSpan.FromSeconds(59));
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);
        Assert.Equal(2, listener.Ids.Length);
        Assert.Null(harness.Checkpoint());

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        var again = await listener.NextAsync();
        Assert.Equal("a", again.NativeMessageId);
        Assert.Equal(2, again.DeliveryCount);
        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 1);
    }

    [Fact]
    public async Task A_retry_delay_longer_than_a_timer_can_hold_is_kept()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((e, _) => new(
            e.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromDays(60)) : SettlementDecision.Complete));
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);

        await harness.AdvanceUntilAsync(TimeSpan.FromDays(10), () => listener.Ids.Length == 2);

        Assert.True(harness.Time.GetUtcNow() - harness.Time.Start >= TimeSpan.FromDays(60));
    }

    [Fact]
    public async Task A_handler_that_throws_gets_the_event_again_after_the_failure_delay()
    {
        await using var harness = new EventHubsHarness(o => o.HandlerFailureDelay = TimeSpan.FromSeconds(10));
        var listener = await harness.ListenAsync((e, _) => e.DeliveryCount == 1 ? throw new InvalidOperationException("boom") : new(SettlementDecision.Complete));
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await EventHubsHarness.UntilAsync(() => harness.Log.Entries.Any(e => e.Id == 603));
        Assert.Single(listener.Ids);

        await harness.AdvanceUntilAsync(TimeSpan.FromSeconds(10), () => listener.Ids.Length == 2);

        Assert.Equal(2, (await listener.NextAsync()).DeliveryCount);
    }

    [Fact]
    public async Task An_ordered_subscription_holds_the_later_events_of_a_key_until_the_retry_and_lets_other_keys_pass()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync(
            (e, _) => new(e.NativeMessageId == "a1" && e.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromMinutes(1)) : SettlementDecision.Complete),
            maxInFlight: 1, ordered: true);
        await harness.SendAsync(
            EventHubsHarness.Envelope("a1", orderingKey: "a"), EventHubsHarness.Envelope("a2", orderingKey: "a"),
            EventHubsHarness.Envelope("b1", orderingKey: "b"), EventHubsHarness.Envelope("a3", orderingKey: "a"));

        Assert.Equal(["a1", "b1"], await listener.NextIdsAsync(2));
        harness.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(["a1", "a2", "a3"], await listener.NextIdsAsync(3));
    }

    [Fact]
    public async Task No_more_events_are_held_than_the_limit_while_the_oldest_is_unsettled()
    {
        await using var harness = new EventHubsHarness(o => o.MaxUnsettledEvents = 3);
        var listener = await harness.ListenAsync((e, _) => new(
            e.NativeMessageId == "e0" && e.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromHours(1)) : SettlementDecision.Deferred), maxInFlight: 100);
        await harness.SendIdsAsync("k", Enumerable.Range(0, 10).Select(i => "e" + i).ToArray());

        Assert.Equal(["e0", "e1", "e2"], await listener.NextIdsAsync(3));
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);

        Assert.Equal(3, listener.Ids.Length);
    }

    [Fact]
    public async Task The_events_in_flight_are_bounded_across_partitions()
    {
        await using var harness = new EventHubsHarness(partitions: 4);
        var listener = await harness.ListenAsync(
            async (_, _) =>
            {
                await Task.Yield();
                return SettlementDecision.Complete;
            },
            maxInFlight: 2);

        for (var i = 0; i < 40; i++)
        {
            await harness.SendIdsAsync(null, "e" + i);
        }

        await listener.NextIdsAsync(40);
        Assert.InRange(listener.PeakConcurrency, 1, 2);
    }

    [Fact]
    public async Task A_rejected_event_is_skipped_logged_and_does_not_come_back()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((e, _) => new(e.NativeMessageId == "b" ? SettlementDecision.Complete : SettlementDecision.Reject("UnknownContract")));
        await harness.SendIdsAsync("k", "a\r\nforged line", "b");
        await listener.NextIdsAsync(2);

        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 1);

        Assert.Equal(2, listener.Ids.Length);
        var entry = Assert.Single(harness.Log.Entries, e => e.Id == 604);
        Assert.Contains("UnknownContract", entry.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("forged", entry.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_without_a_binary_body_is_skipped_and_the_partition_goes_on()
    {
        await using var harness = new EventHubsHarness();
        using var unreadable = harness.Meters.Probe("sinew.consumer.unreadable");
        var listener = await harness.ListenAsync();
        harness.AppendRaw(EventHubsHarness.ValueBody("bad"));
        await harness.SendIdsAsync("k", "good");

        Assert.Equal("good", (await listener.NextAsync()).NativeMessageId);

        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 1);
        Assert.Equal(1, unreadable.Total);
        Assert.Equal(LogLevelError, Assert.Single(harness.Log.Entries, e => e.Id == 605).Level);
        Assert.False(((IFaultReportingReceiver)listener.Receiver).Faulted.IsCompleted);
    }

    private const Microsoft.Extensions.Logging.LogLevel LogLevelError = Microsoft.Extensions.Logging.LogLevel.Error;

    [Fact]
    public async Task Losing_a_partition_cancels_its_handlers_counts_the_loss_and_saves_nothing_more()
    {
        await using var harness = new EventHubsHarness();
        using var lost = harness.Meters.Probe("sinew.consumer.lease.lost");
        var cancelled = new TaskCompletionSource();
        var listener = await harness.ListenAsync(async (e, ct) =>
        {
            if (e.NativeMessageId == "a")
            {
                return SettlementDecision.Complete;
            }

            await using var registration = ct.Register(cancelled.SetResult);
            await cancelled.Task;
            return SettlementDecision.Complete;
        });
        await harness.SendIdsAsync("k", "a", "b");
        await listener.NextIdsAsync(2);

        await harness.Source.TakeAwayAsync("0");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);
        harness.Time.Advance(Tick);
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(1)), CancellationToken.None);

        Assert.Equal(1, lost.Total);
        Assert.Null(harness.Checkpoint());
        Assert.Single(harness.Log.Entries, e => e.Id == 601);
    }

    [Fact]
    public async Task A_partition_lost_while_the_receiver_stops_is_not_saved()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync(async (e, ct) =>
        {
            await Task.Delay(e.NativeMessageId == "a" ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, ct);
            return SettlementDecision.Complete;
        });
        await harness.SendIdsAsync("k", "a", "b");
        await listener.NextIdsAsync(2);

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromHours(1)), CancellationToken.None).AsTask();
        await harness.Source.TakeAwayAsync("0");
        await stopping;

        await EventHubsHarness.UntilAsync(() => listener.Active == 0);
        Assert.Null(harness.Checkpoint());
    }

    [Fact]
    public async Task No_event_starts_once_a_stop_was_asked_for()
    {
        for (var round = 0; round < 200; round++)
        {
            await using var harness = new EventHubsHarness();
            var release = new TaskCompletionSource();
            var listener = await harness.ListenAsync(async (_, _) =>
            {
                await release.Task;
                return SettlementDecision.Complete;
            });
            await harness.SendIdsAsync("k", "a", "b");
            await listener.NextAsync();

            var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromHours(1)), CancellationToken.None).AsTask();
            release.SetResult();
            await stopping;

            Assert.Equal(["a"], listener.Ids);
        }
    }

    [Fact]
    public async Task A_partition_assigned_while_the_receiver_stops_starts_no_handler()
    {
        await using var harness = new EventHubsHarness(partitions: 2);
        var release = new TaskCompletionSource();
        var listener = await harness.ListenAsync(
            async (_, _) =>
            {
                await release.Task;
                return SettlementDecision.Complete;
            },
            maxInFlight: 2);
        await harness.Source.TakeAwayAsync("1");
        await harness.SendIdsAsync(null, "in partition 0");
        await harness.SendIdsAsync(null, "in partition 1");
        await listener.NextAsync();

        var stopping = listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromHours(1)), CancellationToken.None).AsTask();
        harness.Source.Assign("1");
        release.SetResult();
        await stopping;

        Assert.Equal(["in partition 0"], listener.Ids);
        Assert.Null(harness.Checkpoint("1"));
    }

    [Fact]
    public async Task A_partition_that_moves_while_idle_is_not_counted_as_lost()
    {
        await using var harness = new EventHubsHarness();
        using var lost = harness.Meters.Probe("sinew.consumer.lease.lost");
        var listener = await harness.ListenAsync();
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);

        await harness.Source.TakeAwayAsync("0");

        Assert.Equal(0, lost.Total);
        Assert.DoesNotContain(harness.Log.Entries, e => e.Id == 601);
    }

    [Fact]
    public async Task A_partition_that_comes_back_is_read_from_the_checkpoint_with_a_fresh_delivery_count()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((e, _) => new(
            e.NativeMessageId == "b" ? SettlementDecision.RetryLater(TimeSpan.Zero) : SettlementDecision.Complete));
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 0);
        await harness.SendIdsAsync("k", "b");
        await EventHubsHarness.UntilAsync(() => listener.Ids.Length > 5);

        await harness.Source.TakeAwayAsync("0");
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);
        var before = listener.Ids.Length;
        await listener.NextIdsAsync(before - 1);
        harness.Source.Assign("0");

        var again = await listener.NextAsync();
        Assert.Equal("b", again.NativeMessageId);
        Assert.Equal(1, again.DeliveryCount);
    }

    [Fact]
    public async Task Settling_an_event_of_a_lost_partition_returns_normally()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((_, _) => new(SettlementDecision.Deferred));
        await harness.SendIdsAsync("k", "a");
        var held = await listener.NextAsync();
        await harness.Source.TakeAwayAsync("0");

        await held.Received.CompleteAsync(CancellationToken.None);

        harness.Time.Advance(Tick);
        Assert.Null(harness.Checkpoint());
    }

    [Fact]
    public async Task An_event_in_several_sections_with_headers_of_every_kind_arrives_whole()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        var raw = new AmqpAnnotatedMessage(AmqpMessageBody.FromData([new byte[] { 1, 2 }, new byte[] { 3 }]));
        raw.ApplicationProperties["number"] = 1.5;
        raw.ApplicationProperties["letter"] = 'x';
        raw.ApplicationProperties["link"] = new Uri("https://example.test/a");
        raw.ApplicationProperties["time"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        raw.ApplicationProperties["offset"] = new DateTimeOffset(2026, 1, 2, 5, 4, 5, TimeSpan.FromHours(2));
        raw.ApplicationProperties["bytes"] = new byte[] { 1 };
        raw.ApplicationProperties["sinew.delivery"] = "forged";
        harness.AppendRaw(new EventData(raw));

        var received = await listener.NextAsync();

        Assert.Equal(new byte[] { 1, 2, 3 }, received.Payload.ToArray());
        Assert.Equal(
            ["letter=x", "link=https://example.test/a", "number=1.5", "offset=2026-01-02T03:04:05.0000000Z", "time=2026-01-02T03:04:05.0000000Z"],
            received.Headers.Select(h => h.Key + "=" + h.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_event_is_settled_once()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync((_, _) => new(SettlementDecision.Deferred));
        await harness.SendIdsAsync("k", "a");
        var held = await listener.NextAsync();
        await EventHubsHarness.UntilAsync(() => listener.Active == 0);

        await held.Received.RenewLeaseAsync(CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(async () => await held.Received.SettleAsync(SettlementDecision.Deferred, CancellationToken.None));
        await held.Received.CompleteAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await held.Received.RetryLaterAsync(null, CancellationToken.None));
        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 0);
    }

    [Fact]
    public async Task A_checkpoint_that_cannot_be_saved_is_tried_again_and_does_not_stop_delivery()
    {
        await using var harness = new EventHubsHarness();
        harness.Namespace.FailCheckpoint = new Azure.RequestFailedException(503, "busy");
        var listener = await harness.ListenAsync();
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();
        await harness.AdvanceUntilAsync(Tick, () => harness.Log.Entries.Any(e => e.Id == 602));

        await harness.SendIdsAsync("k", "b");
        await listener.NextAsync();
        harness.Namespace.FailCheckpoint = null;

        await harness.AdvanceUntilAsync(Tick, () => harness.Checkpoint() == 1);
        Assert.False(((IFaultReportingReceiver)listener.Receiver).Faulted.IsCompleted);
    }

    [Fact]
    public async Task A_client_whose_loop_ended_is_reported_as_a_fault()
    {
        await using var harness = new EventHubsHarness();
        var receiver = (IFaultReportingReceiver)(await harness.ListenAsync()).Receiver;

        harness.Source.Crash();
        await harness.AdvanceUntilAsync(Tick, () => receiver.Faulted.IsCompleted);

        Assert.Contains(EventHubsHarness.Hub, (await receiver.Faulted).Message, StringComparison.Ordinal);
        Assert.Single(harness.Log.Entries, e => e.Id == 606);
    }

    public static TheoryData<Exception> PermanentErrors => new(new Exception[]
    {
        new EventHubsException(false, "orders", "gone", EventHubsException.FailureReason.ResourceNotFound),
        new UnauthorizedAccessException("no claim"),
        new Azure.RequestFailedException(403, "forbidden"),
        new Azure.RequestFailedException(404, "container gone"),
        new EventHubsException(false, "orders", "listing failed", new Azure.RequestFailedException(403, "forbidden")),
    });

    [Theory]
    [MemberData(nameof(PermanentErrors), DisableDiscoveryEnumeration = true)]
    public async Task An_error_that_does_not_pass_by_itself_is_reported_as_a_fault(Exception error)
    {
        await using var harness = new EventHubsHarness();
        var receiver = (IFaultReportingReceiver)(await harness.ListenAsync()).Receiver;

        harness.Source.Report(error);

        Assert.Same(error, (await receiver.Faulted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).InnerException);
    }

    [Fact]
    public async Task A_passing_error_is_logged_and_the_receiver_goes_on()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();

        harness.Source.Report(new EventHubsException(true, "orders", "busy", EventHubsException.FailureReason.ServiceBusy));
        await harness.SendIdsAsync("k", "a");
        await listener.NextAsync();

        Assert.Single(harness.Log.Entries, e => e.Id == 600);
        Assert.False(((IFaultReportingReceiver)listener.Receiver).Faulted.IsCompleted);
    }

    [Fact]
    public async Task A_normal_stop_is_not_a_fault()
    {
        await using var harness = new EventHubsHarness();
        var receiver = (IFaultReportingReceiver)(await harness.ListenAsync()).Receiver;

        await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(1)), CancellationToken.None);
        harness.Source.Report(new UnauthorizedAccessException());
        await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(1)), CancellationToken.None);

        Assert.False(receiver.Faulted.IsCompleted);
    }

    [Fact]
    public async Task A_receiver_starts_once()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await listener.Receiver.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_backlog_counts_the_events_no_handler_has_seen()
    {
        await using var harness = new EventHubsHarness(o => o.MaxUnsettledEvents = 2, partitions: 2);
        var listener = await harness.ListenAsync((_, _) => new(SettlementDecision.Deferred));
        await harness.SendIdsAsync("k", "a", "b", "c", "d", "e");
        await listener.NextAsync();

        Assert.Equal(4, await ((IBacklogReportingReceiver)listener.Receiver).GetBacklogAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_envelope_carries_the_native_properties_and_the_position()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        await harness.SendAsync(EventHubsHarness.Envelope("first"));
        await harness.SendAsync(EventHubsHarness.Envelope("a", subject: "orders.au", correlationId: "c-1", payload: [9, 8]));
        await listener.NextAsync();

        var envelope = await listener.NextAsync();

        Assert.Equal("0", envelope.Partition);
        Assert.Equal(1, envelope.Offset);
        Assert.Equal(1, envelope.DeliveryCount);
        Assert.Equal(harness.Time.GetUtcNow(), envelope.EnqueuedAt);
        Assert.Equal("a", envelope.NativeMessageId);
        Assert.Equal("c-1", envelope.NativeCorrelationId);
        Assert.Equal("orders.au", envelope.NativeSubject);
        Assert.Equal("application/json", envelope.NativeContentType);
        Assert.Equal([9, 8], envelope.Payload.ToArray());
    }

    [Fact]
    public async Task Properties_of_other_types_become_text_and_values_that_are_not_text_or_reserved_are_left_out()
    {
        await using var harness = new EventHubsHarness();
        var listener = await harness.ListenAsync();
        var data = new EventData(new byte[] { 1 });
        data.Properties["when"] = new DateTime(2026, 12, 5, 11, 30, 0, 123, DateTimeKind.Unspecified);
        data.Properties["offset"] = new DateTimeOffset(2026, 12, 5, 11, 30, 0, TimeSpan.FromHours(10));
        data.Properties["number"] = 1.5;
        data.Properties["flag"] = true;
        data.Properties["bytes"] = new byte[] { 1 };
        data.Properties["map"] = new Dictionary<string, object> { ["a"] = 1 };
        data.Properties["sinew.redeliveries"] = 7;
        harness.AppendRaw(data);

        var headers = (await listener.NextAsync()).Headers;

        Assert.Equal("2026-12-05T11:30:00.1230000Z", headers["when"]);
        Assert.Equal("2026-12-05T01:30:00.0000000Z", headers["offset"]);
        Assert.Equal("1.5", headers["number"]);
        Assert.Equal("True", headers["flag"]);
        Assert.Equal(4, headers.Count);
    }

    [Fact]
    public async Task A_new_consumer_group_starts_with_the_oldest_event_unless_told_otherwise()
    {
        await using var earliest = new EventHubsHarness();
        await earliest.SendIdsAsync("k", "old");
        Assert.Equal("old", (await (await earliest.ListenAsync()).NextAsync()).NativeMessageId);

        await using var latest = new EventHubsHarness(o => o.StartFrom = EventHubsStartPosition.Latest);
        await latest.SendIdsAsync("k", "old");
        var listener = await latest.ListenAsync();
        await latest.SendIdsAsync("k", "new");
        Assert.Equal("new", (await listener.NextAsync()).NativeMessageId);
    }
}
