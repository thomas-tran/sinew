using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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

    private static async Task PlaceAsync(ServiceProvider provider, string sku, int quantity)
    {
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder(sku, quantity), Ct);
    }

    [Fact]
    public async Task Place_order_commits_the_order_and_the_event_and_the_inventory_consumer_reserves_stock_once()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);

        await PlaceAsync(provider, "SKU-1", 2);
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await provider.GetRequiredService<InventoryProgress>().WaitForAsync(1, Ct);

        Assert.Equal(1, relayed.Sent);
        Assert.Equal(1, await ShopDatabase.CountAsync(database, "orders", Ct));
        Assert.Equal(1, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task Two_orders_reserve_stock_twice_and_a_second_relay_cycle_sends_nothing_more()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
        var relay = provider.GetRequiredService<OutboxRelay>();

        await PlaceAsync(provider, "SKU-1", 1);
        await PlaceAsync(provider, "SKU-2", 3);
        var first = await relay.RunOnceAsync(Ct);
        var second = await relay.RunOnceAsync(Ct);
        await provider.GetRequiredService<InventoryProgress>().WaitForAsync(2, Ct);

        Assert.Equal(2, first.Sent);
        Assert.Equal(0, second.Sent);
        Assert.Equal(2, await ShopDatabase.CountAsync(database, "reservations", Ct));
    }

    [Fact]
    public async Task An_order_the_handler_refuses_stages_no_event()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await PlaceAsync(provider, "SKU-1", 0));
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.Equal(0, relayed.Sent);
        Assert.Equal(0, await ShopDatabase.CountAsync(database, "orders", Ct));
    }

    private static async Task<OrderReceipt> PlaceOnceAsync(ServiceProvider provider, string key, string sku, int quantity)
    {
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrderOnce(key, sku, quantity), Ct);
    }

    [Fact]
    public async Task Placing_an_order_twice_with_one_key_stores_one_order_one_event_and_one_reminder()
    {
        await using var database = await NewDatabaseAsync();
        await using var provider = new ServiceCollection().AddShop(database).BuildServiceProvider(validateScopes: true);
        await ShopDatabase.EnsureAsync(database, provider.GetRequiredService<TimeProvider>(), Ct);
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);

        var first = await PlaceOnceAsync(provider, "client-key-1", "SKU-1", 2);
        var retry = await PlaceOnceAsync(provider, "client-key-1", "SKU-1", 2);
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await provider.GetRequiredService<InventoryProgress>().WaitForAsync(1, Ct);

        Assert.Equal(first, retry);
        Assert.Equal(1, await ShopDatabase.CountAsync(database, "orders", Ct));

        // Only the OrderPlaced event is due. The reminder is scheduled a day ahead, and the retry staged nothing more.
        Assert.Equal(1, relayed.Sent);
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
}
