using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>Idempotency receipts and recurring schedules of the EF Core store, through the executor and the scheduler that use them.</summary>
public abstract class ReceiptsAndSchedulesTests(ITestDatabase database)
{
    private static readonly byte[] Hash = [1, 2, 3];

    private static CancellationToken Ct => TestEnvironment.Ct;

    [Fact]
    public async Task A_receipt_commits_or_rolls_back_with_the_rows_of_a_joined_context()
    {
        await using var env = await StartAsync(Clock());

        await Assert.ThrowsAsync<TimeoutException>(async () => await PlaceOrderAsync(env, "k", fail: true));
        Assert.Equal(0, await CountOrdersAsync(env));
        var first = await PlaceOrderAsync(env, "k");
        var repeat = await PlaceOrderAsync(env, "k");

        Assert.Equal(IdempotencyStatus.Executed, first.Status);
        Assert.Equal(IdempotencyStatus.Replayed, repeat.Status);
        Assert.Equal(first.Result!.Value.ToArray(), repeat.Result!.Value.ToArray());
        Assert.Equal(1, await CountOrdersAsync(env));
    }

    [Fact]
    public async Task A_duplicate_that_waits_longer_than_the_limit_is_told_the_request_is_in_progress()
    {
        await using var env = await StartAsync(TimeProvider.System, m => m.ConfigureIdempotency(o => o.ConcurrentWait = TimeSpan.FromMilliseconds(300)));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = RunAsync(env.Services, "k", async _ =>
        {
            started.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            return [1];
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var duplicate = await RunAsync(env.Services, "k", _ => ValueTask.FromResult<byte[]?>([2]));
        release.SetResult();

        Assert.Equal(IdempotencyStatus.InProgress, duplicate.Status);
        Assert.Equal(IdempotencyStatus.Executed, (await first).Status);
    }

    [Fact]
    public async Task Concurrent_duplicates_from_two_processes_run_the_work_once()
    {
        await using var a = await StartAsync(Clock());
        await using var b = SecondProcess(a);
        var runs = 0;
        async ValueTask<byte[]?> Work(CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(20, ct);
            return Encoding.UTF8.GetBytes("only");
        }

        for (var round = 0; round < 10; round++)
        {
            var key = "k" + round;
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => RunAsync(i % 2 == 0 ? a.Services : b, key, Work), Ct)));

            Assert.Equal(round + 1, runs);
            Assert.Equal(1, results.Count(r => r.Status == IdempotencyStatus.Executed));
            Assert.Equal(5, results.Count(r => r.Status == IdempotencyStatus.Replayed));
        }
    }

    [Fact]
    public async Task Keys_that_differ_only_in_case_are_two_receipts()
    {
        await using var env = await StartAsync(Clock());

        await RunAsync(env.Services, "Order-1", _ => ValueTask.FromResult<byte[]?>([1]));
        var other = await RunAsync(env.Services, "order-1", _ => ValueTask.FromResult<byte[]?>([2]));

        Assert.Equal(IdempotencyStatus.Executed, other.Status);
    }

    [Fact]
    public async Task Two_processes_stage_each_occurrence_of_a_recurring_schedule_once()
    {
        var time = Clock();
        await using var a = await StartAsync(time, Nightly);
        await using var b = SecondProcess(a, Nightly);
        var schedulers = new[] { a.Services, b }.Select(p => p.GetRequiredService<RecurringScheduler>()).ToArray();
        await Task.WhenAll(schedulers.Select(s => Task.Run(async () => await s.SyncAsync(Ct), Ct)));
        var fired = 0;

        for (var round = 0; round < 10; round++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            fired += (await Task.WhenAll(schedulers.Select(s => Task.Run(async () => await s.TickAsync(Ct), Ct)))).Sum();
        }

        Assert.Equal(10, fired);
        var claimed = await a.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct);
        Assert.Equal(10, claimed.Select(m => m.Message.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task More_schedule_names_than_one_statement_takes_are_listed_earliest_first()
    {
        var time = Clock();
        await using var env = await StartAsync(time);
        await using var tx = await env.Store.BeginTransactionAsync(Ct);
        var recurring = (IRecurringTransaction)tx;
        await recurring.SyncRecurringAsync("n0001", "every 1m", time.GetUtcNow().AddMinutes(-1), Ct);
        await recurring.SyncRecurringAsync("n2400", "every 1m", time.GetUtcNow().AddMinutes(-2), Ct);
        await recurring.SyncRecurringAsync("removed", "every 1m", time.GetUtcNow().AddMinutes(-3), Ct);
        var names = Enumerable.Range(0, 2500).Select(i => $"n{i:0000}").ToArray();

        var all = await recurring.ListDueRecurringAsync(names, 10, Ct);
        var first = await recurring.ListDueRecurringAsync(names, 1, Ct);
        var none = await recurring.ListDueRecurringAsync([], 10, Ct);

        Assert.Equal(["n2400", "n0001"], all.Select(r => r.Name));
        Assert.Equal(["n2400"], first.Select(r => r.Name));
        Assert.Empty(none);
    }

    [Fact]
    public async Task A_database_created_by_1_0_keeps_working_and_gains_the_tables_when_the_script_runs_again()
    {
        await using var env = await StartAsync(Clock());
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var schema = database.Provider == EfCoreStoreProvider.PostgreSql ? $"\"{env.Schema}\"" : $"[{env.Schema}]";
#pragma warning disable EF1002 // Generated schema name.
        await db.Database.ExecuteSqlRawAsync($"DROP TABLE {schema}.receipt; DROP TABLE {schema}.recurring;", Ct);
#pragma warning restore EF1002

        var deleted = await env.Store.DeleteExpiredReceiptsAsync(100, Ct);
        await EfCoreSchema.EnsureAsync(db, TimeProvider.System, Ct);
        var run = await RunAsync(env.Services, "k", _ => ValueTask.FromResult<byte[]?>([1]));

        Assert.Equal(0, deleted);
        Assert.Equal(IdempotencyStatus.Executed, run.Status);
    }

    [Fact]
    public async Task The_tables_add_nothing_to_the_migrations_of_the_application()
    {
        await using var env = await StartAsync(Clock());
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var model = db.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        var tables = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model).OfType<CreateTableOperation>().Select(t => t.Name);

        Assert.Equal(["orders"], tables);
    }

    private static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    private static void Nightly(SinewMessagingBuilder messaging) =>
        messaging.Recurring("nightly", RecurringSchedule.Every(TimeSpan.FromMinutes(1)), new OrderShipped(Guid.Empty));

    private Task<TestEnvironment> StartAsync(TimeProvider time, Action<SinewMessagingBuilder>? configure = null) =>
        TestEnvironment.CreateAsync(database, time, services => AddMessaging(services, configure));

    private ServiceProvider SecondProcess(TestEnvironment first, Action<SinewMessagingBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(first.Services.GetRequiredService<TimeProvider>());
        services.AddSingleton(new TestSchema(first.Schema));
        services.AddDbContext<TestDb>(options => database.Use(options).UseSinewMessaging().ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>());
        AddMessaging(services, configure);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static void AddMessaging(IServiceCollection services, Action<SinewMessagingBuilder>? configure)
    {
        services.AddSinew();
        services.AddSinewMessaging(m =>
        {
            m.ServiceName = "shop";
            m.UseEntityFrameworkCore<TestDb>();
            m.UseInMemoryTransport();
            m.AddContract(HandlerContextJson.Default.OrderShipped, destination: "shipments");
            configure?.Invoke(m);
        });
    }

    private static async Task<IdempotencyResult> RunAsync(IServiceProvider process, string key, Func<CancellationToken, ValueTask<byte[]?>> work)
    {
        await using var scope = process.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        return await scope.ServiceProvider.GetRequiredService<IdempotentExecutor>().ExecuteAsync("place-order", key, Hash, work, ct: Ct);
    }

    private static async Task<IdempotencyResult> PlaceOrderAsync(TestEnvironment env, string key, bool fail = false)
    {
        await using var scope = env.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        using var joined = scope.ServiceProvider.GetRequiredService<StoreTransactionAccessor>().Use(env.Store.Join(db));

        var result = await scope.ServiceProvider.GetRequiredService<IdempotentExecutor>().ExecuteAsync("place-order", key, Hash, async ct =>
        {
            var order = new Order { Id = Guid.NewGuid(), Sku = "sku", Quantity = 1 };
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            return fail ? throw new TimeoutException("Fails after the save.") : order.Id.ToByteArray();
        }, ct: Ct);
        await transaction.CommitAsync(Ct);
        return result;
    }

    private static async Task<int> CountOrdersAsync(TestEnvironment env)
    {
        await using var scope = env.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TestDb>().Orders.CountAsync(Ct);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlReceiptsAndSchedulesTests(PostgresFixture database) : ReceiptsAndSchedulesTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerReceiptsAndSchedulesTests(SqlServerFixture database) : ReceiptsAndSchedulesTests(database);
