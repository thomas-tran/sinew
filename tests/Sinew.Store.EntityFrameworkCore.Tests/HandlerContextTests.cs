using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Testing;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

[Message("shop.order-paid", Version = 1)]
public sealed record OrderPaid(Guid OrderId) : IIntegrationEvent;

[Message("shop.stock-counted", Version = 1)]
public sealed record StockCounted(Guid OrderId) : IIntegrationEvent;

[Message("shop.order-shipped", Version = 1)]
public sealed record OrderShipped(Guid OrderId) : IIntegrationEvent;

[JsonSerializable(typeof(OrderPaid))]
[JsonSerializable(typeof(StockCounted))]
[JsonSerializable(typeof(OrderShipped))]
internal sealed partial class HandlerContextJson : JsonSerializerContext;

/// <summary>An application service that writes through the injected context and knows nothing of messaging.</summary>
public sealed class OrderRepository(TestDb db)
{
    public TestDb Db => db;

    public async Task AddAsync(Guid orderId, CancellationToken ct)
    {
        db.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = orderId.ToString(), Quantity = 1 });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Makes the first deliveries fail after the handler has saved, and records what the handler was given.</summary>
public sealed class HandlerScript
{
    private int _failures;

    public int FailFirst { get; init; }

    public ConcurrentQueue<bool> InjectedIsTransactionContext { get; } = new();

    public ConcurrentQueue<CallerKind> Callers { get; } = new();

    public void Record(TestDb injected, StoreTransactionAccessor transactions, ICallerContext caller)
    {
        InjectedIsTransactionContext.Enqueue(ReferenceEquals(injected, ((EfCoreStoreTransaction<TestDb>)transactions.Current!).Context));
        Callers.Enqueue(caller.Kind);
        if (Interlocked.Increment(ref _failures) <= FailFirst)
        {
            throw new TimeoutException("Fails after the save.");
        }
    }
}

public sealed class OrderPaidHandler(OrderRepository orders, IDispatcher dispatcher, StoreTransactionAccessor transactions, ICallerContext caller, HandlerScript script)
    : IEventHandler<OrderPaid>
{
    public async ValueTask HandleAsync(OrderPaid evt, CancellationToken ct)
    {
        await orders.AddAsync(evt.OrderId, ct);
        await dispatcher.PublishAsync(new OrderShipped(evt.OrderId), ct);
        script.Record(orders.Db, transactions, caller);
    }
}

public sealed class StockCountedHandler(OrderRepository orders, StoreTransactionAccessor transactions, ICallerContext caller, HandlerScript script)
    : IBatchHandler<StockCounted>
{
    public async ValueTask HandleAsync(MessageBatch<StockCounted> batch, CancellationToken ct)
    {
        foreach (var item in batch)
        {
            await orders.AddAsync(item.Message.OrderId, ct);
        }

        script.Record(orders.Db, transactions, caller);
    }
}

/// <summary>What a handler's injected context belongs to, through the consumer host on a real database.</summary>
public abstract class HandlerContextTests(ITestDatabase database)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writes_through_an_injected_context_are_undone_when_the_delivery_fails_and_made_once_when_it_succeeds(bool pooled)
    {
        var script = new HandlerScript { FailFirst = 2 };
        await using var app = await StartAsync(script, shareContext: true, pooled);

        await app.Host.PublishAsync(new OrderPaid(Guid.NewGuid()), ct: TestEnvironment.Ct);
        await app.SettledAsync("paid");

        Assert.Equal(1, await app.CountOrdersAsync());
        Assert.Equal(1, await app.CountStagedAsync("shop.order-shipped"));
        Assert.Equal([true, true, true], script.InjectedIsTransactionContext);
        Assert.All(script.Callers, kind => Assert.Equal(CallerKind.Workload, kind));
    }

    [Fact]
    public async Task A_batch_handler_gets_the_context_of_its_batch()
    {
        var script = new HandlerScript { FailFirst = 1 };
        await using var app = await StartAsync(script, shareContext: true);

        await app.Host.PublishAsync(new StockCounted(Guid.NewGuid()), ct: TestEnvironment.Ct);
        await app.SettledAsync("counted");

        Assert.Equal(1, await app.CountOrdersAsync());
        Assert.All(script.InjectedIsTransactionContext, Assert.True);
    }

    [Fact]
    public async Task Without_the_option_an_injected_context_stays_outside_the_transaction_as_in_1_0()
    {
        var script = new HandlerScript { FailFirst = 1 };
        await using var app = await StartAsync(script, shareContext: false);

        await app.Host.PublishAsync(new OrderPaid(Guid.NewGuid()), ct: TestEnvironment.Ct);
        await app.SettledAsync("paid");

        Assert.Equal(2, await app.CountOrdersAsync());
        Assert.Equal([false, false], script.InjectedIsTransactionContext);
    }

    [Fact]
    public async Task A_pooled_context_goes_back_to_the_pool_clean()
    {
        await using var app = await StartAsync(new HandlerScript(), shareContext: true, pooled: true);
        for (var i = 0; i < 5; i++)
        {
            await app.Host.PublishAsync(new OrderPaid(Guid.NewGuid()), ct: TestEnvironment.Ct);
        }

        await app.SettledAsync("paid", count: 5);

        await using var scope = app.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(5, await db.Orders.CountAsync(TestEnvironment.Ct));
    }

    private async Task<App> StartAsync(HandlerScript script, bool shareContext, bool pooled = false)
    {
        // Creates the schema and its tables, and nothing else: the host below has its own services.
        var env = await TestEnvironment.CreateAsync(database, TimeProvider.System);
        var broker = new InMemoryTransport("memory", TimeProvider.System);
        void Options(DbContextOptionsBuilder options) => database.Use(options)
            .UseSinewMessaging()
            .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>();
        var host = await TestHost.StartAsync(
            s => s.AddTestsModule(),
            services: s =>
            {
                s.AddSingleton(new TestSchema(env.Schema)).AddSingleton(script).AddScoped<OrderRepository>();
                _ = pooled ? s.AddDbContextPool<TestDb>(Options, poolSize: 2) : s.AddDbContext<TestDb>(Options);
                s.AddScoped<IBatchHandler<StockCounted>, StockCountedHandler>();
                s.AddSinewMessaging(messaging =>
                {
                    messaging.ServiceName = "shop";
                    messaging.UseEntityFrameworkCore<TestDb>(store => store.ShareContextWithHandlers = shareContext);
                    messaging.UseSharedInMemoryTransport(broker);
                    messaging.AddContract(HandlerContextJson.Default.OrderPaid, destination: "paid");
                    messaging.AddContract(HandlerContextJson.Default.StockCounted, destination: "counted");
                    messaging.AddContract(HandlerContextJson.Default.OrderShipped, destination: "shipped");
                    messaging.ConfigureRelay(relay => relay.IdlePollInterval = TimeSpan.FromMilliseconds(20));
                    void Retry(SubscriptionOptions options) => options.FailurePolicy = FailurePolicies.ExponentialRetry(5, TimeSpan.Zero, TimeSpan.Zero);
                    messaging.Subscribe("paid", "billing", Retry);
                    messaging.SubscribeBatch<StockCounted>("counted", "stock", batch => batch.MaxWait = TimeSpan.FromMilliseconds(20), Retry);
                    messaging.UseHost();
                });
            });
        await host.StartHostedServicesAsync(TestEnvironment.Ct);
        return new App(env, broker, host);
    }

    private sealed record App(TestEnvironment Env, InMemoryTransport Broker, TestHost Host) : IAsyncDisposable
    {
        public async Task SettledAsync(string queue, int count = 1)
        {
            var seen = 0;
            await Broker.WaitForSettlementAsync(m => m.Source == queue && m.Kind != SettlementKind.RetryLater && ++seen == count, Timeout, TestEnvironment.Ct);
            Assert.All(Broker.Settlements.Where(m => m.Source == queue), m => Assert.NotEqual(SettlementKind.Reject, m.Kind));
        }

        public async Task<int> CountOrdersAsync()
        {
            await using var scope = Env.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TestDb>().Orders.CountAsync(TestEnvironment.Ct);
        }

        public async Task<int> CountStagedAsync(string contract)
        {
            await using var scope = Env.Services.CreateAsyncScope();
            var helper = scope.ServiceProvider.GetRequiredService<TestDb>();
            var table = helper.Database.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>().DelimitIdentifier("outbox", Env.Schema);
#pragma warning disable EF1002 // The schema name is the test's own.
            return await helper.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS \"Value\" FROM {table} WHERE message_type = {{0}}", contract).SingleAsync(TestEnvironment.Ct);
#pragma warning restore EF1002
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Broker.DisposeAsync();
            await Env.DisposeAsync();
        }
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlHandlerContextTests(PostgresFixture database) : HandlerContextTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerHandlerContextTests(SqlServerFixture database) : HandlerContextTests(database);
