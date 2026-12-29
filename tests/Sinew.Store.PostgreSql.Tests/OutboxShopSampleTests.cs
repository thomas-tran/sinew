using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OutboxShop;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Runs samples/OutboxShop against a real PostgreSQL, so the sample the guide shows is the sample that works.</summary>
[Trait("Category", "Integration")]
public sealed class OutboxShopSampleTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A database of its own, because the sample uses a fixed schema name.</summary>
    private async Task<NpgsqlDataSource> NewDatabaseAsync()
    {
        var name = "shop_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionString))
        await using (var create = admin.CreateCommand($"CREATE DATABASE {name}"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        var builder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = name };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    /// <summary>An <see cref="IMeterFactory"/> private to one test, so the signal below counts only this test's deliveries.</summary>
    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly ConcurrentBag<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    /// <summary>
    /// Counts deliveries the consumer has settled, read from the <c>sinew.consumer.handled</c> metric. The consumer records it after the
    /// handler and the inbox record committed, so a test waits on this instead of sleeping.
    /// </summary>
    private sealed class SettledSignal : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly SemaphoreSlim _settled = new(0);

        public SettledSignal(TestMeterFactory factory)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == "sinew.consumer.handled")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, _, _) => _settled.Release());
            _listener.Start();
        }

        public async Task WaitForAsync(int deliveries)
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            guard.CancelAfter(TimeSpan.FromSeconds(30));
            for (var i = 0; i < deliveries; i++)
            {
                await _settled.WaitAsync(guard.Token);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _settled.Dispose();
        }
    }

    private sealed class ShopHost(IHost host, SettledSignal signal, TestMeterFactory meters) : IAsyncDisposable
    {
        public IHost Host => host;

        public SettledSignal Signal => signal;

        public async ValueTask DisposeAsync()
        {
            host.Dispose();
            signal.Dispose();
            meters.Dispose();
            await ValueTask.CompletedTask;
        }
    }

    /// <summary>Builds the sample through the consumer host, with a short relay poll so the test does not wait on the default.</summary>
    private static async Task<ShopHost> StartShopAsync(NpgsqlDataSource database, bool createTables = true)
    {
        var meters = new TestMeterFactory();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<IMeterFactory>(meters);
        builder.Services.AddShop(database, messaging => messaging.ConfigureRelay(relay => relay.IdlePollInterval = TimeSpan.FromMilliseconds(50)));
        var host = builder.Build();
        if (createTables)
        {
            await ShopDatabase.EnsureAsync(database, host.Services.GetRequiredService<TimeProvider>(), Ct);
        }

        var shop = new ShopHost(host, new SettledSignal(meters), meters);
        await host.StartAsync(Ct);
        return shop;
    }

    private static async Task PlaceAsync(IServiceProvider services, string sku, int quantity)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder(sku, quantity), Ct);
    }

    [Fact]
    public async Task Host_runs_relay_and_consumer_so_a_placed_order_reserves_stock_once()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);

        await PlaceAsync(shop.Host.Services, "SKU-1", 2);
        await shop.Signal.WaitForAsync(1);
        await shop.Host.StopAsync(Ct);

        Assert.Equal(1, await ShopDatabase.CountAsync(database, "orders", Ct));
        Assert.Equal(1, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task Two_orders_reserve_stock_twice()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);

        await PlaceAsync(shop.Host.Services, "SKU-1", 1);
        await PlaceAsync(shop.Host.Services, "SKU-2", 3);
        await shop.Signal.WaitForAsync(2);
        await shop.Host.StopAsync(Ct);

        Assert.Equal(2, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task An_event_published_outside_a_handler_is_staged_and_delivered()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);
        var import = new OrderImport(shop.Host.Services.GetRequiredService<IServiceScopeFactory>());

        await import.AnnounceAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 2), Ct);
        await shop.Signal.WaitForAsync(1);
        await shop.Host.StopAsync(Ct);

        Assert.Equal(1, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task An_order_the_handler_refuses_stages_no_event()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await PlaceAsync(shop.Host.Services, "SKU-1", 0));
        var relayed = await shop.Host.Services.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await shop.Host.StopAsync(Ct);

        Assert.Equal(0, relayed.Sent);
        Assert.Equal(0, await ShopDatabase.CountAsync(database, "orders", Ct));
    }

    [Fact]
    public async Task Health_checks_report_the_relay_and_the_store_as_healthy_while_the_host_runs()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);
        await PlaceAsync(shop.Host.Services, "SKU-1", 1);
        await shop.Signal.WaitForAsync(1);

        // The consumer can receive the event before the relay records the end of the cycle that sent it, so the relay check is
        // briefly "no cycle completed yet". That is correct behaviour; the test waits for the cycle to be recorded.
        var health = shop.Host.Services.GetRequiredService<HealthCheckService>();
        var report = await health.CheckHealthAsync(Ct);
        for (var waited = 0; report.Status != HealthStatus.Healthy && waited < 100; waited++)
        {
            await Task.Delay(100, Ct);
            report = await health.CheckHealthAsync(Ct);
        }

        await shop.Host.StopAsync(Ct);

        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    private static async Task<OrderReceipt> PlaceOnceAsync(IServiceProvider provider, string key, string sku, int quantity)
    {
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrderOnce(key, sku, quantity), Ct);
    }

    [Fact]
    public async Task Placing_an_order_twice_with_one_key_stores_one_order_one_event_and_one_reminder()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database);

        var first = await PlaceOnceAsync(shop.Host.Services, "client-key-1", "SKU-1", 2);
        var retry = await PlaceOnceAsync(shop.Host.Services, "client-key-1", "SKU-1", 2);
        await shop.Signal.WaitForAsync(1);

        Assert.Equal(first, retry);
        Assert.Equal(1, await ShopDatabase.CountAsync(database, "orders", Ct));

        // One OrderPlaced event was delivered. The reminder is scheduled a day ahead, and the retry staged nothing more.
        Assert.Equal(2, await ShopDatabase.CountAsync(database, "outbox", Ct));
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_order_is_refused_and_stores_nothing_more()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);
        await PlaceOnceAsync(provider, "client-key-1", "SKU-1", 2);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await PlaceOnceAsync(provider, "client-key-1", "SKU-9", 5));

        Assert.Equal(1, await ShopDatabase.CountAsync(database, "orders", Ct));
    }

    [Fact]
    public async Task A_reminder_can_be_cancelled_before_it_is_due_and_then_is_never_sent()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        var scheduler = scope.ServiceProvider.GetRequiredService<IMessageScheduler>();

        var reminder = await Reminders.RemindInADayAsync(scheduler, Guid.NewGuid(), Ct);
        var cancelled = await Reminders.PaidAsync(scheduler, reminder, Ct);
        var cancelledAgain = await Reminders.PaidAsync(scheduler, reminder, Ct);
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.True(cancelled);
        Assert.False(cancelledAgain);
        Assert.Equal(0, relayed.Sent);
    }

    /// <summary>A connection string to a database that does not exist yet.</summary>
    private string MissingDatabase() =>
        new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "First-Start-" + Guid.NewGuid().ToString("N")[..12] }.ConnectionString;

    [Fact]
    public async Task First_start_creates_the_database_and_every_table_and_a_second_start_keeps_the_data()
    {
        var connectionString = MissingDatabase();

        await FirstStart.RunAsync(connectionString, ["--migrate"], Ct);
        await using var database = NpgsqlDataSource.Create(connectionString);
        await using (var shop = await StartShopAsync(database, createTables: false))
        {
            await PlaceAsync(shop.Host.Services, "SKU-1", 2);
            await shop.Signal.WaitForAsync(1);
            await shop.Host.StopAsync(Ct);
        }

        await FirstStart.RunAsync(connectionString, ["--migrate"], Ct);

        Assert.Equal(1, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task Several_instances_that_start_first_at_the_same_time_all_succeed()
    {
        for (var round = 0; round < 5; round++)
        {
            var connectionString = MissingDatabase();

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => FirstStart.RunAsync(connectionString, ["--migrate"], Ct), Ct)));

            await using var database = NpgsqlDataSource.Create(connectionString);
            Assert.Equal(0, await ShopDatabase.CountAsync(database, "orders", Ct));
            Assert.Equal(2, await ShopDatabase.CountAsync(database, "schema_version", Ct));
        }
    }

    [Fact]
    public async Task The_tables_of_the_shop_can_be_created_by_several_instances_at_the_same_time()
    {
        for (var round = 0; round < 10; round++)
        {
            await using var database = await NewDatabaseAsync();
            await using (var schema = database.CreateCommand($"CREATE SCHEMA {ShopDatabase.Schema}"))
            {
                await schema.ExecuteNonQueryAsync(Ct);
            }

            // Opened first, or the time to connect would spread the instances out and hide the race.
            var pooled = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => database.OpenConnectionAsync(Ct).AsTask()));
            await Task.WhenAll(pooled.Select(connection => connection.DisposeAsync().AsTask()));

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ShopDatabase.CreateShopTablesAsync(database, Ct), Ct)));

            Assert.Equal(0, await ShopDatabase.CountAsync(database, "orders", Ct));
        }
    }

    [Fact]
    public async Task In_development_the_service_creates_the_database_and_then_runs()
    {
        var connectionString = MissingDatabase();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var (running, started) = RunService(connectionString, stop.Token);
        await Task.WhenAny(running, started);
        while (!running.IsCompleted && !await LeaseTakenAsync(connectionString))
        {
            await Task.Delay(100, Ct);
        }

        Assert.False(running.IsCompleted, "The service stopped before its relay took a lease.");
        await stop.CancelAsync();
        await running;
    }

    /// <summary>
    /// Runs the service and reports when its host has started: a stop before that cancels the start, which then throws. The sample keeps its
    /// host to itself, so the host is taken from the event that it writes when it is built, on this thread and before the first await.
    /// </summary>
    private static (Task Running, Task Started) RunService(string connectionString, CancellationToken ct)
    {
        var thread = Environment.CurrentManagedThreadId;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostEvents = new Observer<KeyValuePair<string, object?>>(e =>
        {
            if (e is { Key: "HostBuilt", Value: IHost host } && Environment.CurrentManagedThreadId == thread)
            {
                host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(started.SetResult);
            }
        });
        using var listening = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name == "Microsoft.Extensions.Hosting")
            {
                listener.Subscribe(hostEvents);
            }
        }));

        return (FirstStart.RunAsync(connectionString, ["--environment", "Development"], ct), started.Task);
    }

    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    /// <summary>The relay takes a lease in its first cycle, so a lease row shows that the tables exist and the relay runs.</summary>
    private static async Task<bool> LeaseTakenAsync(string connectionString)
    {
        await using var database = NpgsqlDataSource.Create(connectionString);
        try
        {
            return await ShopDatabase.CountAsync(database, "lease", Ct) > 0;
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_service_without_its_tables_starts_unhealthy_and_recovers_when_they_exist()
    {
        await using var database = await NewDatabaseAsync();
        await using var shop = await StartShopAsync(database, createTables: false);
        var health = shop.Host.Services.GetRequiredService<HealthCheckService>();

        var cycle = await Assert.ThrowsAsync<PostgresException>(() => shop.Host.Services.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct));
        var missing = await health.CheckHealthAsync(Ct);
        await ShopDatabase.EnsureAsync(database, TimeProvider.System, Ct);
        while ((await health.CheckHealthAsync(Ct)).Status != HealthStatus.Healthy)
        {
            await Task.Delay(50, Ct);
        }

        await shop.Host.StopAsync(Ct);

        Assert.Equal(PostgresErrorCodes.UndefinedTable, cycle.SqlState);
        Assert.Equal(HealthStatus.Unhealthy, missing.Entries["outbox-relay"].Status);
        Assert.Equal(HealthStatus.Healthy, missing.Entries["message-store"].Status);
    }

    [Fact]
    public async Task The_runtime_role_can_run_the_service_but_cannot_create_the_tables()
    {
        var connectionString = MissingDatabase();
        await FirstStart.RunAsync(connectionString, ["--migrate"], Ct);
        var role = "shop_app_" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        await using (var owner = NpgsqlDataSource.Create(connectionString))
        await using (var grant = owner.CreateCommand($"CREATE ROLE {role} LOGIN PASSWORD '{password}';" + FirstStart.GrantScript(role)))
        {
            await grant.ExecuteNonQueryAsync(Ct);
        }

        await using var database = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString) { Username = role, Password = password }.ConnectionString);
        await using var shop = await StartShopAsync(database, createTables: false);
        await PlaceAsync(shop.Host.Services, "SKU-1", 2);
        await shop.Signal.WaitForAsync(1);
        await shop.Host.StopAsync(Ct);

        Assert.Equal(1, await ShopDatabase.CountAsync(database, "reservations", Ct));
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ShopDatabase.EnsureAsync(database, TimeProvider.System, Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }
}
