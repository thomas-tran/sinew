using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Encryption;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Scheduling;

/// <summary>Recurring messages: stored, fired once per due time however many schedulers tick, and deterministic on the fake clock.</summary>
public class RecurringSchedulerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OrderShipped Nightly = new(Guid.Empty, "nightly");

    private static OutboxApp App(RecurringSchedule? schedule = null, Missed missed = Missed.RunOnce, Action<SinewMessagingBuilder>? more = null) =>
        OutboxApp.Create(b =>
        {
            b.Recurring("rebuild", schedule ?? RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Nightly, missed);
            more?.Invoke(b);
        });

    private static RecurringScheduler NewScheduler(OutboxApp app) => app.Provider.GetRequiredService<RecurringScheduler>();

    [Fact]
    public async Task Nothing_fires_before_the_first_due_time_and_one_occurrence_fires_at_it()
    {
        await using var app = App();
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);

        var early = await scheduler.TickAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        var due = await scheduler.TickAsync(Ct);
        var again = await scheduler.TickAsync(Ct);

        Assert.Equal(0, early);
        Assert.Equal(1, due);
        Assert.Equal(0, again);
        Assert.Equal(1, (await app.Relay.RunOnceAsync(Ct)).Sent);
    }

    [Fact]
    public async Task The_occurrence_has_a_message_id_derived_from_the_schedule_name_and_the_due_time()
    {
        await using var app = App();
        var sink = await app.ListenAsync("shipping");
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        var due = app.Time.GetUtcNow();

        await scheduler.TickAsync(Ct);
        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(RecurringScheduler.OccurrenceId("rebuild", due), CollectingSink.IdOf(await sink.NextAsync()));
    }

    [Fact]
    public void Occurrence_ids_are_deterministic_version_7_and_differ_by_name_and_due_time()
    {
        var due = new DateTimeOffset(2026, 12, 6, 9, 15, 0, TimeSpan.Zero);

        var id = RecurringScheduler.OccurrenceId("rebuild", due);

        Assert.Equal(id, RecurringScheduler.OccurrenceId("rebuild", due));
        Assert.NotEqual(id, RecurringScheduler.OccurrenceId("other", due));
        Assert.NotEqual(id, RecurringScheduler.OccurrenceId("rebuild", due.AddMinutes(15)));
        Assert.Equal(7, Guid.ParseExact(id, "D").Version);
    }

    [Fact]
    public async Task A_restart_neither_repeats_nor_loses_an_occurrence()
    {
        await using var app = App();
        var first = NewScheduler(app);
        await first.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(1, await first.TickAsync(Ct));

        // A new process: a new scheduler over the same store.
        var restarted = NewScheduler(app);
        await restarted.SyncAsync(Ct);
        var sameInstant = await restarted.TickAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        var nextDue = await restarted.TickAsync(Ct);

        Assert.Equal(0, sameInstant);
        Assert.Equal(1, nextDue);
    }

    [Fact]
    public async Task Two_schedulers_ticking_at_once_stage_each_occurrence_once()
    {
        await using var app = App(RecurringSchedule.Every(TimeSpan.FromMinutes(1)));
        var a = NewScheduler(app);
        var b = NewScheduler(app);
        await a.SyncAsync(Ct);
        var fired = 0;

        for (var round = 0; round < 100; round++)
        {
            app.Time.Advance(TimeSpan.FromMinutes(1));
            var results = await Task.WhenAll(Task.Run(() => a.TickAsync(Ct), Ct), Task.Run(() => b.TickAsync(Ct), Ct));
            fired += results.Sum();
        }

        Assert.Equal(100, fired);
        var staged = await app.ClaimAllAsync();
        Assert.Equal(100, staged.Select(m => m.Message.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task After_downtime_run_once_stages_one_catch_up_for_the_latest_missed_time_and_moves_on()
    {
        await using var app = App(RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Missed.RunOnce);
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromHours(3));
        var latestDue = RecurringSchedule.Every(TimeSpan.FromMinutes(15)).NextAfter(app.Time.GetUtcNow().AddMinutes(-15))!.Value;

        var fired = await scheduler.TickAsync(Ct);
        var again = await scheduler.TickAsync(Ct);

        Assert.Equal(1, fired);
        Assert.Equal(0, again);
        var staged = Assert.Single(await app.ClaimAllAsync());
        Assert.Equal(RecurringScheduler.OccurrenceId("rebuild", latestDue), staged.Message.MessageId);
        Assert.Equal(1, app.Measure.Sum("sinew.recurring.runs", "outcome", "missed"));
    }

    [Fact]
    public async Task After_downtime_skip_stages_nothing_and_waits_for_the_next_due_time()
    {
        await using var app = App(RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Missed.Skip);
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromHours(3));

        var afterOutage = await scheduler.TickAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        var nextDue = await scheduler.TickAsync(Ct);

        Assert.Equal(0, afterOutage);
        Assert.Equal(1, nextDue);
        Assert.Equal(1, app.Measure.Sum("sinew.recurring.runs", "outcome", "skipped"));
    }

    [Fact]
    public async Task A_tick_a_little_late_is_not_missed_even_with_the_skip_policy()
    {
        await using var app = App(RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Missed.Skip);
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);

        app.Time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(30));

        Assert.Equal(1, await scheduler.TickAsync(Ct));
        Assert.Equal(1, app.Measure.Sum("sinew.recurring.runs", "outcome", "run"));
    }

    [Fact]
    public async Task A_changed_schedule_text_recomputes_the_next_due_time_on_sync()
    {
        await using var app = App(RecurringSchedule.Every(TimeSpan.FromHours(1)));
        await NewScheduler(app).SyncAsync(Ct);

        // The next deployment runs the schedule every 10 minutes instead.
        await using var changed = OutboxApp.Create(
            b => b.Recurring("rebuild", RecurringSchedule.Every(TimeSpan.FromMinutes(10)), Nightly), store: app.InnerStore, time: app.Time);
        await changed.Provider.GetRequiredService<RecurringScheduler>().SyncAsync(Ct);
        changed.Time.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(1, await changed.Provider.GetRequiredService<RecurringScheduler>().TickAsync(Ct));
    }

    [Fact]
    public async Task A_schedule_in_the_store_that_this_service_no_longer_defines_does_not_fire()
    {
        await using var app = App();
        await NewScheduler(app).SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));

        // Same store, definitions removed from code.
        await using var removed = OutboxApp.Create(store: app.InnerStore, time: app.Time);
        var fired = await removed.Provider.GetRequiredService<RecurringScheduler>().TickAsync(Ct);

        Assert.Equal(0, fired);
    }

    [Fact]
    public async Task Due_schedules_this_service_no_longer_defines_do_not_crowd_its_own_out_of_a_tick()
    {
        await using var old = OutboxApp.Create(b =>
        {
            b.Recurring("archive-1", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Nightly);
            b.Recurring("archive-2", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Nightly);
        });
        await NewScheduler(old).SyncAsync(Ct);
        old.Time.Advance(TimeSpan.FromMinutes(1));
        await using var current = OutboxApp.Create(
            b =>
            {
                b.Recurring("rebuild", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Nightly);
                b.ConfigureRecurring(o => o.MaxSchedulesPerTick = 1);
            },
            store: old.InnerStore,
            time: old.Time);
        var scheduler = NewScheduler(current);
        await scheduler.SyncAsync(Ct);
        old.Time.Advance(TimeSpan.FromMinutes(15));

        Assert.Equal(1, await scheduler.TickAsync(Ct));
    }

    [Fact]
    public async Task A_schedule_that_fails_to_stage_does_not_stop_the_others_and_is_counted()
    {
        await using var app = App(more: b => b.Recurring("report", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), Nightly));
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        app.Store.FailNextCommit = true;

        var first = await scheduler.TickAsync(Ct);
        var retried = await scheduler.TickAsync(Ct);

        Assert.Equal(1, first);
        Assert.Equal(1, retried);
        Assert.Equal(1, app.Measure.Sum("sinew.recurring.runs", "outcome", "failed"));
    }

    [Fact]
    public async Task Sync_refuses_a_schedule_whose_message_has_no_registered_contract()
    {
        await using var app = OutboxApp.Create(b => b.Recurring("bad", RecurringSchedule.Every(TimeSpan.FromMinutes(1)), new NeverRegistered(Guid.Empty)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await NewScheduler(app).SyncAsync(Ct));

        Assert.Contains("bad", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sync_refuses_a_cron_expression_that_no_date_satisfies()
    {
        await using var app = OutboxApp.Create(b => b.Recurring("never", RecurringSchedule.Cron("0 0 0 30 FEB *"), Nightly));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await NewScheduler(app).SyncAsync(Ct));

        Assert.Contains("never", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registering_two_schedules_with_one_name_is_refused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => OutboxApp.Create(b =>
        {
            b.Recurring("rebuild", RecurringSchedule.Every(TimeSpan.FromMinutes(1)), Nightly);
            b.Recurring("rebuild", RecurringSchedule.Every(TimeSpan.FromMinutes(2)), Nightly);
        }));

        Assert.Contains("rebuild", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cron_schedule_fires_at_its_time_of_day()
    {
        await using var app = App(RecurringSchedule.Cron("0 0 10 * * *"));
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);

        app.Time.SetUtcNow(new DateTimeOffset(2026, 12, 6, 9, 59, 59, TimeSpan.Zero));
        var before = await scheduler.TickAsync(Ct);
        app.Time.SetUtcNow(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        var at = await scheduler.TickAsync(Ct);

        Assert.Equal(0, before);
        Assert.Equal(1, at);
    }

    // Refuses a payload that contains "bad", so a schedule of such a message fails at every tick.
    private sealed class RefusingProfile : IWireProfile
    {
        public string Name => "refusing";

        public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) =>
            System.Text.Encoding.UTF8.GetString(payload.Span).Contains("bad", StringComparison.Ordinal) ? "refused" : null;

        public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => CloudEventsWireProfile.Instance.Write(header, payload);

        public bool TryRead(IncomingEnvelope envelope, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReceivedWire? received, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? failure) =>
            CloudEventsWireProfile.Instance.TryRead(envelope, out received, out failure);
    }

    [Fact]
    public async Task A_schedule_that_keeps_failing_does_not_keep_the_other_schedules_from_running()
    {
        await using var app = OutboxApp.Create(b =>
        {
            b.UseWireProfile(new RefusingProfile());
            b.Recurring("failing", RecurringSchedule.Every(TimeSpan.FromMinutes(5)), new OrderShipped(Guid.Empty, "bad"));
            b.Recurring("healthy", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), new OrderShipped(Guid.Empty, "ok"));
            b.ConfigureRecurring(o => o.MaxSchedulesPerTick = 1);
        });
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));

        var staged = 0;
        for (var tick = 0; tick < 5 && staged == 0; tick++)
        {
            staged = await scheduler.TickAsync(Ct);
        }

        Assert.Equal(1, staged);
    }

    [Fact]
    public async Task A_schedule_that_fails_again_is_held_back_so_it_does_not_fail_on_every_tick()
    {
        await using var app = App();
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));

        for (var tick = 0; tick < 3; tick++)
        {
            app.Store.FailNextCommit = true;
            await scheduler.TickAsync(Ct);
        }

        Assert.Equal(2, app.Measure.Sum("sinew.recurring.runs", "outcome", "failed"));
    }

    [Fact]
    public async Task RunAsync_when_the_store_is_down_at_start_keeps_retrying_instead_of_stopping_the_host()
    {
        await using var app = App();
        var scheduler = NewScheduler(app);
        app.Store.FailBeginTransactions = 3;
        using var stop = new CancellationTokenSource();

        var running = scheduler.RunAsync(stop.Token);
        var rounds = 0;
        while (app.Store.FailBeginTransactions > 0 && !running.IsCompleted && rounds++ < 1000)
        {
            app.Time.Advance(TimeSpan.FromSeconds(31));
            await Task.Yield();
        }

        Assert.False(running.IsCompleted, "RunAsync ended while the store was down.");
        await stop.CancelAsync();
        await running;
        Assert.Equal(0, app.Store.FailBeginTransactions);
    }

    [Fact]
    public async Task RunAsync_refuses_an_unusable_definition_at_once()
    {
        await using var app = OutboxApp.Create(b => b.Recurring("bad", RecurringSchedule.Every(TimeSpan.FromMinutes(1)), new NeverRegistered(Guid.Empty)));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await NewScheduler(app).RunAsync(Ct));
    }

    [Fact]
    public async Task A_store_failure_while_staging_leaves_the_occurrence_due_for_the_next_tick()
    {
        await using var app = App();
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        app.Store.FailNextCommit = true;

        var failed = await scheduler.TickAsync(Ct);
        var retried = await scheduler.TickAsync(Ct);

        Assert.Equal(0, failed);
        Assert.Equal(1, retried);
    }

    [Fact]
    public async Task An_encrypted_occurrence_stays_due_while_the_key_provider_is_down_and_the_start_does_not_need_it()
    {
        var keys = new KeyProviderWithOutage(new StaticMessageKeyProvider(MessageKey.Generate("k1"))) { IsDown = true };
        await using var app = OutboxApp.Create(b => b
            .UseKeyProvider(keys)
            .AddContract(WiringJsonContext.Default.SecretOrderPlaced, "orders", encrypt: true)
            .Recurring("secret", RecurringSchedule.Every(TimeSpan.FromMinutes(15)), new SecretOrderPlaced(Guid.Empty, "SKU-1")));
        var sink = await app.ListenAsync("orders");
        var scheduler = NewScheduler(app);
        await scheduler.SyncAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(15));
        var due = app.Time.GetUtcNow();

        var failed = await scheduler.TickAsync(Ct);
        keys.IsDown = false;
        var retried = await scheduler.TickAsync(Ct);
        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, failed);
        Assert.Equal(1, retried);
        Assert.Equal(1, app.Measure.Sum("sinew.recurring.runs", "outcome", "failed"));
        Assert.Equal(RecurringScheduler.OccurrenceId("secret", due), CollectingSink.IdOf(await sink.NextAsync()));
    }

    private sealed class KeyProviderWithOutage(IMessageKeyProvider inner) : IMessageKeyProvider
    {
        public bool IsDown { get; set; }

        public ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct) =>
            IsDown ? throw new TimeoutException("The key vault did not answer.") : inner.GetCurrentKeyIdAsync(contract, tenant, ct);

        public ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct) => inner.GetKeyAsync(keyId, ct);
    }
}
