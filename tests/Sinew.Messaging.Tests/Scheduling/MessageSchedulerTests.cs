using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Scheduling;

/// <summary>User-facing scheduling: <c>ScheduleAsync</c> stages through the same transaction path as <c>PublishAsync</c>, and cancel works until the relay claims the row.</summary>
public class MessageSchedulerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderShipped Shipped() => new(Guid.NewGuid(), "post");

    private static async Task Committed(OutboxApp app, Func<Task> work)
    {
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using var _ = app.Transactions.Use(transaction);
        await work();
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task A_delayed_message_is_not_sent_before_its_due_time_and_is_sent_after_it()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.FromHours(1), Ct);

        app.Time.Advance(TimeSpan.FromMinutes(59));
        var early = await app.Relay.RunOnceAsync(Ct);
        app.Time.Advance(TimeSpan.FromMinutes(1));
        var due = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, early.Sent);
        Assert.Equal(1, due.Sent);
        await sink.NextAsync();
    }

    [Fact]
    public async Task A_message_scheduled_at_a_point_in_time_is_sent_when_the_clock_reaches_it()
    {
        await using var app = OutboxApp.Create();
        var at = app.Time.GetUtcNow().AddDays(2);
        await app.Scheduler.ScheduleAsync(Shipped(), at, Ct);

        app.Time.SetUtcNow(at.AddTicks(-TimeSpan.TicksPerMillisecond));
        var early = await app.Relay.RunOnceAsync(Ct);
        app.Time.SetUtcNow(at);
        var due = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, early.Sent);
        Assert.Equal(1, due.Sent);
    }

    [Fact]
    public async Task A_due_time_in_the_past_is_sent_at_once()
    {
        await using var app = OutboxApp.Create();
        await app.Scheduler.ScheduleAsync(Shipped(), app.Time.GetUtcNow().AddHours(-3), Ct);

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
    }

    [Fact]
    public async Task The_returned_id_is_the_message_id_the_consumer_sees()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(id.Value, CollectingSink.IdOf(await sink.NextAsync()).ToString("D"));
    }

    [Fact]
    public async Task Scheduling_in_a_scope_transaction_commits_with_it()
    {
        await using var app = OutboxApp.Create();
        await Committed(app, async () => await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct));

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
    }

    [Fact]
    public async Task Scheduling_in_a_transaction_that_rolls_back_schedules_nothing()
    {
        await using var app = OutboxApp.Create();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
        }

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, result.Sent);
    }

    [Fact]
    public async Task Scheduling_without_a_transaction_is_durable_in_a_transaction_of_its_own()
    {
        await using var app = OutboxApp.Create();
        await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.FromMinutes(5), Ct);

        // A process restart is a new relay over the same store.
        var restarted = app.CreateRelay("after-restart");
        app.Time.Advance(TimeSpan.FromMinutes(5));
        var result = await restarted.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
        Assert.Equal(1, app.Measure.Sum("sinew.schedule.scheduled", "sinew.staging", "own-transaction"));
    }

    [Fact]
    public async Task Cancelling_before_the_relay_claims_the_row_means_it_is_never_sent()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.FromHours(1), Ct);

        var cancelled = await app.Scheduler.CancelScheduledAsync(id, Ct);
        app.Time.Advance(TimeSpan.FromHours(2));
        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.True(cancelled);
        Assert.Equal(0, result.Sent);
        Assert.Empty(sink.Deliveries);
        Assert.Equal(1, app.Measure.Sum("sinew.schedule.cancelled", "sinew.result", "cancelled"));
    }

    [Fact]
    public async Task Cancelling_twice_or_cancelling_an_unknown_id_is_a_no_op()
    {
        await using var app = OutboxApp.Create();
        var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.FromHours(1), Ct);

        var first = await app.Scheduler.CancelScheduledAsync(id, Ct);
        var second = await app.Scheduler.CancelScheduledAsync(id, Ct);
        var unknown = await app.Scheduler.CancelScheduledAsync(new ScheduledMessageId(Guid.NewGuid().ToString("D")), Ct);

        Assert.True(first);
        Assert.False(second);
        Assert.False(unknown);
    }

    [Fact]
    public async Task Cancelling_after_the_relay_claimed_the_row_reports_false_and_the_message_is_delivered()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
        await app.Relay.RunOnceAsync(Ct);

        var cancelled = await app.Scheduler.CancelScheduledAsync(id, Ct);

        Assert.False(cancelled);
        await sink.NextAsync();
        Assert.Equal(1, app.Measure.Sum("sinew.schedule.cancelled", "sinew.result", "not-cancellable"));
    }

    [Fact]
    public async Task A_cancel_in_a_transaction_that_rolls_back_keeps_the_message()
    {
        await using var app = OutboxApp.Create();
        var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            Assert.True(await app.Scheduler.CancelScheduledAsync(id, Ct));
        }

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
    }

    [Fact]
    public async Task Scheduling_and_cancelling_in_one_transaction_leaves_nothing()
    {
        await using var app = OutboxApp.Create();
        await Committed(app, async () =>
        {
            var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
            Assert.True(await app.Scheduler.CancelScheduledAsync(id, Ct));
        });

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, result.Sent);
    }

    [Fact]
    public async Task The_callers_tenant_is_kept_and_another_tenant_cannot_cancel()
    {
        await using var app = OutboxApp.Create();
        await using var seller1 = app.NewScope(new TenantCaller("seller-1"));
        await using var seller2 = app.NewScope(new TenantCaller("seller-2"));
        var id = await seller1.ServiceProvider.GetRequiredService<IMessageScheduler>().ScheduleAsync(Shipped(), TimeSpan.FromHours(1), Ct);

        var foreign = await seller2.ServiceProvider.GetRequiredService<IMessageScheduler>().CancelScheduledAsync(id, Ct);
        var own = await seller1.ServiceProvider.GetRequiredService<IMessageScheduler>().CancelScheduledAsync(id, Ct);

        Assert.False(foreign);
        Assert.True(own);
    }

    [Fact]
    public async Task A_negative_delay_is_refused()
    {
        await using var app = OutboxApp.Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.FromSeconds(-1), Ct));
    }

    [Fact]
    public async Task A_message_without_a_registered_contract_is_refused_with_the_fix()
    {
        await using var app = OutboxApp.Create();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await app.Scheduler.ScheduleAsync(new NeverRegistered(Guid.NewGuid()), TimeSpan.Zero, Ct));

        Assert.Contains("contract", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_cancelled_token_is_honoured_before_anything_is_staged()
    {
        await using var app = OutboxApp.Create();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, cancelled.Token));
        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, result.Sent);
    }

    [Fact]
    public void The_id_round_trips_through_its_string_form()
    {
        var id = new ScheduledMessageId(Guid.NewGuid().ToString("D"));

        Assert.Equal(id, ScheduledMessageId.Parse(id.ToString()));
        Assert.True(ScheduledMessageId.TryParse(id.ToString(), out var parsed));
        Assert.Equal(id, parsed);
        Assert.False(ScheduledMessageId.TryParse("", out _));
        Assert.Throws<FormatException>(() => ScheduledMessageId.Parse(""));
    }

    [Fact]
    public async Task Cancelling_races_the_relay_so_that_a_true_answer_always_means_never_delivered()
    {
        // Each round schedules a due row, then lets a relay cycle and a cancel run at once. Whatever the interleaving, the answer
        // must tell the truth: true means the message never arrives, false means it does.
        await using var app = OutboxApp.Create();
        var contradictions = 0;

        for (var round = 0; round < 200; round++)
        {
            var id = await app.Scheduler.ScheduleAsync(Shipped(), TimeSpan.Zero, Ct);
            var relayTask = Task.Run(() => app.Relay.RunOnceAsync(Ct), Ct);
            var cancelTask = Task.Run(async () => await app.Scheduler.CancelScheduledAsync(id, Ct), Ct);
            await Task.WhenAll(relayTask, cancelTask);
            var laterCycle = await app.Relay.RunOnceAsync(Ct);

            var cancelled = await cancelTask;
            var sent = (await relayTask).Sent + laterCycle.Sent;
            if (cancelled == (sent == 1))
            {
                contradictions++;
            }
        }

        Assert.Equal(0, contradictions);
    }

    private sealed class TenantCaller(string tenant) : ICallerContext
    {
        public CallerKind Kind => CallerKind.User;

        public string? UserId => "u-1";

        public string? ServiceId => null;

        public string? Tenant => tenant;

        public DateTimeOffset? Deadline => null;

        public string? ActingFor => null;

        public IReadOnlyList<Claim> Claims => [];
    }
}
