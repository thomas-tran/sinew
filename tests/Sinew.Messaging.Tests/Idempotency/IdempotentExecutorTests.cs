using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Idempotency;

/// <summary>Handler-level receipts: a keyed operation runs once, a repeat gets the stored result, and the result commits with the work.</summary>
public class IdempotentExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] HashA = [1, 2, 3];
    private static readonly byte[] HashB = [9, 9, 9];

    private static IdempotentExecutor Executor(OutboxApp app) => app.Services.GetRequiredService<IdempotentExecutor>();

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

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static ValueTask<byte[]?> Result(string text) => ValueTask.FromResult<byte[]?>(Bytes(text));

    [Fact]
    public async Task The_first_call_runs_the_work_and_a_repeat_returns_the_stored_result_without_running_it()
    {
        await using var app = OutboxApp.Create();
        var runs = 0;
        ValueTask<byte[]?> Work(CancellationToken _) { runs++; return Result("order-1"); }

        var first = await Executor(app).ExecuteAsync("place-order", "k1", HashA, Work, ct: Ct);
        var repeat = await Executor(app).ExecuteAsync("place-order", "k1", HashA, Work, ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, first.Status);
        Assert.Equal(IdempotencyStatus.Replayed, repeat.Status);
        Assert.Equal(Bytes("order-1"), repeat.Result!.Value.ToArray());
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task The_same_key_with_a_different_request_is_a_mismatch_and_runs_nothing()
    {
        await using var app = OutboxApp.Create();
        await Executor(app).ExecuteAsync("place-order", "k1", HashA, _ => Result("a"), ct: Ct);
        var ran = false;

        var result = await Executor(app).ExecuteAsync("place-order", "k1", HashB, _ => { ran = true; return Result("b"); }, ct: Ct);

        Assert.Equal(IdempotencyStatus.RequestMismatch, result.Status);
        Assert.False(ran);
    }

    [Fact]
    public async Task Keys_are_separate_per_scope_and_per_tenant()
    {
        await using var app = OutboxApp.Create();
        await Executor(app).ExecuteAsync("a", "k", HashA, _ => Result("1"), ct: Ct);
        await using var otherTenant = app.NewScope(new TenantCaller("t2"));
        var ranOtherScope = false;
        var ranOtherTenant = false;

        await Executor(app).ExecuteAsync("b", "k", HashA, _ => { ranOtherScope = true; return Result("2"); }, ct: Ct);
        await otherTenant.ServiceProvider.GetRequiredService<IdempotentExecutor>()
            .ExecuteAsync("a", "k", HashA, _ => { ranOtherTenant = true; return Result("3"); }, ct: Ct);

        Assert.True(ranOtherScope);
        Assert.True(ranOtherTenant);
    }

    [Fact]
    public async Task A_work_failure_leaves_no_receipt_so_the_retry_runs_again()
    {
        await using var app = OutboxApp.Create();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Executor(app).ExecuteAsync("s", "k", HashA, _ => throw new InvalidOperationException("boom"), ct: Ct));
        var runs = 0;

        var retry = await Executor(app).ExecuteAsync("s", "k", HashA, _ => { runs++; return Result("ok"); }, ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, retry.Status);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_crash_at_commit_rolls_back_the_work_and_the_receipt_together()
    {
        await using var app = OutboxApp.Create();
        app.Store.FailNextCommit = true;
        var executions = 0;
        async ValueTask<byte[]?> Work(CancellationToken ct)
        {
            // Work that stages an event in the same transaction: it must not survive a commit failure.
            await app.Scheduler.ScheduleAsync(new OrderShipped(Guid.NewGuid(), "x"), TimeSpan.Zero, ct);
            executions++;
            return Bytes("done");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Executor(app).ExecuteAsync("s", "k", HashA, Work, ct: Ct));
        var retry = await Executor(app).ExecuteAsync("s", "k", HashA, Work, ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, retry.Status);
        Assert.Equal(2, executions);
        Assert.Single(await app.ClaimAllAsync());
    }

    [Fact]
    public async Task A_declined_result_is_rolled_back_and_leaves_the_key_free()
    {
        await using var app = OutboxApp.Create();

        var declined = await Executor(app).ExecuteAsync("s", "k", HashA, _ => ValueTask.FromResult<byte[]?>(null), ct: Ct);
        var retry = await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("ok"), ct: Ct);

        Assert.Equal(IdempotencyStatus.Declined, declined.Status);
        Assert.Equal(IdempotencyStatus.Executed, retry.Status);
    }

    [Fact]
    public async Task Work_run_by_the_executor_stages_events_in_the_same_transaction_as_the_receipt()
    {
        await using var app = OutboxApp.Create();
        async ValueTask<byte[]?> Work(CancellationToken ct)
        {
            await app.Scheduler.ScheduleAsync(new OrderShipped(Guid.NewGuid(), "x"), TimeSpan.Zero, ct);
            return Bytes("done");
        }

        await Executor(app).ExecuteAsync("s", "k", HashA, Work, ct: Ct);
        await Executor(app).ExecuteAsync("s", "k", HashA, Work, ct: Ct);

        Assert.Single(await app.ClaimAllAsync());
    }

    [Fact]
    public async Task A_receipt_expires_after_its_window_and_the_key_can_run_again()
    {
        await using var app = OutboxApp.Create();
        var runs = 0;
        ValueTask<byte[]?> Work(CancellationToken _) { runs++; return Result("r"); }
        await Executor(app).ExecuteAsync("s", "k", HashA, Work, TimeSpan.FromHours(1), Ct);

        app.Time.Advance(TimeSpan.FromMinutes(59));
        var within = await Executor(app).ExecuteAsync("s", "k", HashA, Work, TimeSpan.FromHours(1), Ct);
        app.Time.Advance(TimeSpan.FromMinutes(2));
        var after = await Executor(app).ExecuteAsync("s", "k", HashA, Work, TimeSpan.FromHours(1), Ct);

        Assert.Equal(IdempotencyStatus.Replayed, within.Status);
        Assert.Equal(IdempotencyStatus.Executed, after.Status);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task The_default_window_is_24_hours()
    {
        await using var app = OutboxApp.Create();
        await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("r"), ct: Ct);

        app.Time.Advance(TimeSpan.FromHours(23));
        var within = await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("r"), ct: Ct);
        app.Time.Advance(TimeSpan.FromHours(2));
        var after = await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("r"), ct: Ct);

        Assert.Equal(IdempotencyStatus.Replayed, within.Status);
        Assert.Equal(IdempotencyStatus.Executed, after.Status);
    }

    [Fact]
    public async Task Concurrent_duplicates_run_the_work_once_and_every_caller_gets_the_same_result()
    {
        await using var app = OutboxApp.Create();
        var runs = 0;
        async ValueTask<byte[]?> Work(CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            await Task.Yield();
            return Bytes("only");
        }

        for (var round = 0; round < 50; round++)
        {
            var key = "k" + round;
            var before = runs;
            var scopes = Enumerable.Range(0, 8).Select(_ => app.NewScope(CallerContext.System("test"))).ToList();
            try
            {
                var results = await Task.WhenAll(scopes.Select(s => Task.Run(
                    async () => await s.ServiceProvider.GetRequiredService<IdempotentExecutor>().ExecuteAsync("s", key, HashA, Work, ct: Ct), Ct)));

                Assert.Equal(1, runs - before);
                Assert.Equal(1, results.Count(r => r.Status == IdempotencyStatus.Executed));
                Assert.All(results, r => Assert.Equal(Bytes("only"), r.Result!.Value.ToArray()));
            }
            finally
            {
                foreach (var scope in scopes)
                {
                    await scope.DisposeAsync();
                }
            }
        }
    }

    [Fact]
    public async Task A_duplicate_arriving_while_the_first_is_still_running_waits_then_replays()
    {
        await using var app = OutboxApp.Create();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var firstTask = Task.Run(async () => await Executor(app).ExecuteAsync("s", "k", HashA, async _ =>
        {
            started.SetResult();
            await release.Task;
            return Bytes("slow");
        }, ct: Ct), Ct);
        await started.Task;
        await using var second = app.NewScope(CallerContext.System("test"));
        var secondTask = Task.Run(async () => await second.ServiceProvider.GetRequiredService<IdempotentExecutor>()
            .ExecuteAsync("s", "k", HashA, _ => throw new InvalidOperationException("must not run"), ct: Ct), Ct);

        await Task.Delay(50, Ct);
        Assert.False(secondTask.IsCompleted);
        release.SetResult();

        Assert.Equal(IdempotencyStatus.Executed, (await firstTask).Status);
        var replay = await secondTask;
        Assert.Equal(IdempotencyStatus.Replayed, replay.Status);
        Assert.Equal(Bytes("slow"), replay.Result!.Value.ToArray());
    }

    [Fact]
    public async Task A_duplicate_that_waits_longer_than_the_concurrent_wait_reports_in_progress()
    {
        await using var app = OutboxApp.Create(b => b.ConfigureIdempotency(o => o.ConcurrentWait = TimeSpan.FromSeconds(5)));
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var firstTask = Task.Run(async () => await Executor(app).ExecuteAsync("s", "k", HashA, async _ =>
        {
            started.SetResult();
            await release.Task;
            return Bytes("slow");
        }, ct: Ct), Ct);
        await started.Task;
        await using var second = app.NewScope(CallerContext.System("test"));
        var secondTask = Task.Run(async () => await second.ServiceProvider.GetRequiredService<IdempotentExecutor>()
            .ExecuteAsync("s", "k", HashA, _ => throw new InvalidOperationException("must not run"), ct: Ct), Ct);

        // The duplicate arms its wait on the fake clock when its task first runs. One Advance before that leaves a timer that nothing
        // ever fires, so advance until the duplicate gives up; the guard turns a hang into a failure.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        while (!secondTask.IsCompleted)
        {
            await ticker.WaitForNextTickAsync(guard.Token);
            app.Time.Advance(TimeSpan.FromSeconds(6));
        }

        var result = await secondTask;
        release.SetResult();
        await firstTask;

        Assert.Equal(IdempotencyStatus.InProgress, result.Status);
    }

    [Fact]
    public async Task Inside_a_joined_transaction_the_receipt_rolls_back_with_the_owner()
    {
        await using var app = OutboxApp.Create();
        var transaction = await app.Store.BeginTransactionAsync(Ct);
        await using (transaction)
        {
            using (app.Transactions.Use(transaction))
            {
                await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("joined"), ct: Ct);
            }

            // The owner rolls back by disposing without committing.
        }

        var runs = 0;
        var retry = await Executor(app).ExecuteAsync("s", "k", HashA, _ => { runs++; return Result("again"); }, ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, retry.Status);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_joined_transaction_that_commits_makes_the_receipt_visible()
    {
        await using var app = OutboxApp.Create();
        var transaction = await app.Store.BeginTransactionAsync(Ct);
        await using (transaction)
        {
            using (app.Transactions.Use(transaction))
            {
                await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("joined"), ct: Ct);
            }

            await transaction.CommitAsync(Ct);
        }

        var repeat = await Executor(app).ExecuteAsync("s", "k", HashA, _ => throw new InvalidOperationException("must not run"), ct: Ct);

        Assert.Equal(IdempotencyStatus.Replayed, repeat.Status);
        Assert.Equal(Bytes("joined"), repeat.Result!.Value.ToArray());
    }

    [Fact]
    public async Task Declining_inside_a_joined_transaction_is_refused_because_the_executor_cannot_roll_back_the_owner()
    {
        await using var app = OutboxApp.Create();
        var transaction = await app.Store.BeginTransactionAsync(Ct);
        await using (transaction)
        using (app.Transactions.Use(transaction))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await Executor(app).ExecuteAsync("s", "k", HashA, _ => ValueTask.FromResult<byte[]?>(null), ct: Ct));
        }
    }

    [Fact]
    public async Task Purge_removes_expired_receipts_only()
    {
        await using var app = OutboxApp.Create();
        await Executor(app).ExecuteAsync("s", "short", HashA, _ => Result("1"), TimeSpan.FromHours(1), Ct);
        await Executor(app).ExecuteAsync("s", "long", HashA, _ => Result("2"), TimeSpan.FromDays(7), Ct);
        app.Time.Advance(TimeSpan.FromHours(2));

        var purged = await Executor(app).PurgeExpiredAsync(100, Ct);

        Assert.Equal(1, purged);
    }

    [Fact]
    public async Task The_typed_overload_serialises_request_and_result_and_replays_the_result()
    {
        await using var app = OutboxApp.Create();
        var runs = 0;
        ValueTask<Placed> Work(CancellationToken _) { runs++; return ValueTask.FromResult(new Placed("order-7")); }

        var first = await Executor(app).ExecuteAsync("s", "k", new Place("sku", 2), Work, IdemJson.Default.Place, IdemJson.Default.Placed, ct: Ct);
        var repeat = await Executor(app).ExecuteAsync("s", "k", new Place("sku", 2), Work, IdemJson.Default.Place, IdemJson.Default.Placed, ct: Ct);
        var changed = await Executor(app).ExecuteAsync("s", "k", new Place("sku", 3), Work, IdemJson.Default.Place, IdemJson.Default.Placed, ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, first.Status);
        Assert.Equal(IdempotencyStatus.Replayed, repeat.Status);
        Assert.Equal(new Placed("order-7"), repeat.Value);
        Assert.Equal(IdempotencyStatus.RequestMismatch, changed.Status);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Outcomes_are_counted()
    {
        await using var app = OutboxApp.Create();
        await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("1"), ct: Ct);
        await Executor(app).ExecuteAsync("s", "k", HashA, _ => Result("1"), ct: Ct);
        await Executor(app).ExecuteAsync("s", "k", HashB, _ => Result("1"), ct: Ct);

        Assert.Equal(1, app.Measure.Sum("sinew.idempotency.requests", "outcome", "executed"));
        Assert.Equal(1, app.Measure.Sum("sinew.idempotency.requests", "outcome", "replayed"));
        Assert.Equal(1, app.Measure.Sum("sinew.idempotency.requests", "outcome", "mismatch"));
    }

    [Fact]
    public async Task A_key_that_is_not_a_guid_works_because_keys_are_opaque_text()
    {
        await using var app = OutboxApp.Create();

        var result = await Executor(app).ExecuteAsync("s", "order:2026/12 ünï", HashA, _ => Result("1"), ct: Ct);

        Assert.Equal(IdempotencyStatus.Executed, result.Status);
    }
}

public sealed record Place(string Sku, int Quantity);

public sealed record Placed(string OrderId);

[JsonSerializable(typeof(Place))]
[JsonSerializable(typeof(Placed))]
internal sealed partial class IdemJson : JsonSerializerContext;
