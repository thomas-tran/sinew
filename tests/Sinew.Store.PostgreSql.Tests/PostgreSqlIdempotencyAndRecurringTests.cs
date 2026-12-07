using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// Receipts and recurring schedules against a real PostgreSQL. A restart is a second data source and service provider over the same
/// schema and clock, so nothing survives in memory between them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlIdempotencyAndRecurringTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] HashA = [1, 2, 3];
    private static readonly byte[] HashB = [4, 5, 6];

    private sealed class Process : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly NpgsqlDataSource _dataSource;

        private Process(ServiceProvider provider, NpgsqlDataSource dataSource)
        {
            _provider = provider;
            _dataSource = dataSource;
        }

        public RecurringScheduler Recurring => _provider.GetRequiredService<RecurringScheduler>();

        public OutboxRelay Relay => _provider.GetRequiredService<OutboxRelay>();

        public PostgreSqlMessageStore Store => _provider.GetRequiredService<PostgreSqlMessageStore>();

        public static async Task<Process> StartAsync(string connectionString, string schema, FakeTimeProvider time, bool recurring = false)
        {
            var dataSource = NpgsqlDataSource.Create(connectionString);
            await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, Ct);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(time);
            services.AddSinew();
            services.AddSinewMessaging(m =>
            {
                m.ServiceName = "orders";
                m.UsePostgreSql(dataSource, o => o.Schema = schema);
                m.UseInMemoryTransport();
                m.AddContract(OrderEventsJson.Default.OrderPlacedEvent, destination: "orders", orderingKey: e => e.OrderId.ToString());
                if (recurring)
                {
                    m.Recurring("rebuild", RecurringSchedule.Every(TimeSpan.FromMinutes(1)), new OrderPlacedEvent(Guid.Empty, "nightly"));
                }
            });
            return new Process(services.BuildServiceProvider(validateScopes: true), dataSource);
        }

        /// <summary>A request scope: its own caller, accessor and executor, as one HTTP request or message has.</summary>
        public AsyncServiceScope NewRequest()
        {
            var scope = _provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
            return scope;
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _dataSource.DisposeAsync();
        }
    }

    private static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    private static ValueTask<byte[]?> Result(string text) => ValueTask.FromResult<byte[]?>(Encoding.UTF8.GetBytes(text));

    private static async Task<IdempotencyResult> RunAsync(Process process, string key, byte[] hash, Func<CancellationToken, ValueTask<byte[]?>> work, TimeSpan? window = null)
    {
        await using var scope = process.NewRequest();
        return await scope.ServiceProvider.GetRequiredService<IdempotentExecutor>().ExecuteAsync("place-order", key, hash, work, window, Ct);
    }

    [Fact]
    public async Task A_receipt_committed_by_one_process_is_replayed_by_another_after_a_restart()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using (var first = await Process.StartAsync(postgres.ConnectionString, schema, time))
        {
            await RunAsync(first, "k", HashA, _ => Result("order-1"));
        }

        await using var restarted = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var ran = false;
        var repeat = await RunAsync(restarted, "k", HashA, _ => { ran = true; return Result("order-2"); });
        var mismatch = await RunAsync(restarted, "k", HashB, _ => Result("x"));

        Assert.Equal(IdempotencyStatus.Replayed, repeat.Status);
        Assert.Equal("order-1", Encoding.UTF8.GetString(repeat.Result!.Value.Span));
        Assert.Equal(IdempotencyStatus.RequestMismatch, mismatch.Status);
        Assert.False(ran);
    }

    [Fact]
    public async Task A_failed_attempt_leaves_nothing_behind_and_the_retry_runs()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await RunAsync(process, "k", HashA, _ => throw new InvalidOperationException("crash")));
        var retry = await RunAsync(process, "k", HashA, _ => Result("ok"));

        Assert.Equal(IdempotencyStatus.Executed, retry.Status);
    }

    [Fact]
    public async Task A_receipt_expires_on_the_store_clock()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        await RunAsync(process, "k", HashA, _ => Result("1"), TimeSpan.FromHours(1));

        time.Advance(TimeSpan.FromMinutes(59));
        var within = await RunAsync(process, "k", HashA, _ => Result("2"), TimeSpan.FromHours(1));
        time.Advance(TimeSpan.FromMinutes(2));
        var after = await RunAsync(process, "k", HashA, _ => Result("3"), TimeSpan.FromHours(1));

        Assert.Equal(IdempotencyStatus.Replayed, within.Status);
        Assert.Equal(IdempotencyStatus.Executed, after.Status);
    }

    [Fact]
    public async Task Purge_deletes_expired_receipts()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        await RunAsync(process, "a", HashA, _ => Result("1"), TimeSpan.FromHours(1));
        await RunAsync(process, "b", HashA, _ => Result("2"), TimeSpan.FromDays(2));
        time.Advance(TimeSpan.FromHours(2));

        await using var scope = process.NewRequest();
        var purged = await scope.ServiceProvider.GetRequiredService<IdempotentExecutor>().PurgeExpiredAsync(100, Ct);

        Assert.Equal(1, purged);
    }

    [Fact]
    public async Task Concurrent_duplicates_from_two_processes_run_the_work_once()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var a = await Process.StartAsync(postgres.ConnectionString, schema, time);
        await using var b = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var runs = 0;
        async ValueTask<byte[]?> Work(CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(20, ct);
            return Encoding.UTF8.GetBytes("only");
        }

        for (var round = 0; round < 20; round++)
        {
            var key = "k" + round;
            var before = runs;
            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() => RunAsync(i % 2 == 0 ? a : b, key, HashA, Work), Ct));
            var results = await Task.WhenAll(tasks);

            Assert.Equal(1, runs - before);
            Assert.Equal(1, results.Count(r => r.Status == IdempotencyStatus.Executed));
            Assert.Equal(5, results.Count(r => r.Status == IdempotencyStatus.Replayed));
        }
    }

    [Fact]
    public async Task Staged_events_and_the_receipt_commit_together_and_a_replay_stages_nothing_more()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        await using var scope = process.NewRequest();
        var executor = scope.ServiceProvider.GetRequiredService<IdempotentExecutor>();
        var scheduler = scope.ServiceProvider.GetRequiredService<IMessageScheduler>();
        async ValueTask<byte[]?> Staging(CancellationToken ct)
        {
            await scheduler.ScheduleAsync(new OrderPlacedEvent(Guid.NewGuid(), "sku"), TimeSpan.Zero, ct);
            return Encoding.UTF8.GetBytes("done");
        }

        await executor.ExecuteAsync("s", "k", HashA, Staging, ct: Ct);
        await executor.ExecuteAsync("s", "k", HashA, Staging, ct: Ct);

        var claimed = await process.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct);
        Assert.Single(claimed);
    }

    [Fact]
    public async Task A_recurring_schedule_survives_a_restart_and_two_processes_stage_each_occurrence_once()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using (var first = await Process.StartAsync(postgres.ConnectionString, schema, time, recurring: true))
        {
            await first.Recurring.SyncAsync(Ct);
        }

        await using var a = await Process.StartAsync(postgres.ConnectionString, schema, time, recurring: true);
        await using var b = await Process.StartAsync(postgres.ConnectionString, schema, time, recurring: true);
        await a.Recurring.SyncAsync(Ct);
        var fired = 0;

        for (var round = 0; round < 10; round++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            var results = await Task.WhenAll(Task.Run(() => a.Recurring.TickAsync(Ct), Ct), Task.Run(() => b.Recurring.TickAsync(Ct), Ct));
            fired += results.Sum();
        }

        Assert.Equal(10, fired);
        var claimed = await a.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct);
        Assert.Equal(10, claimed.Select(m => m.Message.MessageId).Distinct().Count());
    }
}
