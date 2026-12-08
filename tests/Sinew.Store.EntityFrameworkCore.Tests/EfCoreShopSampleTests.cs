using System;
using System.Threading;
using System.Threading.Tasks;
using EfCoreShop;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>Runs samples/EfCoreShop against each real database, so the sample the guide shows is the sample that works.</summary>
public abstract class EfCoreShopSampleTests(ITestDatabase database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A database of its own, because the sample uses a fixed schema name.
    private async Task<ServiceProvider> StartAsync()
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var useDatabase = await database.CreateDatabaseAsync(Ct);
        var provider = new ServiceCollection().AddShop(useDatabase).BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await ShopDatabase.EnsureAsync(scope.ServiceProvider.GetRequiredService<ShopDb>(), provider.GetRequiredService<TimeProvider>(), Ct);
        return provider;
    }

    private static async Task PlaceAsync(ServiceProvider provider, string sku, int quantity)
    {
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("sample-test"));
        await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PlaceOrder(sku, quantity), Ct);
    }

    private static async Task<(int Orders, int Reservations)> CountAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        return (await db.Orders.CountAsync(Ct), await db.Reservations.CountAsync(Ct));
    }

    [Fact]
    public async Task Place_order_commits_the_order_and_the_event_and_the_inventory_consumer_reserves_stock_once()
    {
        await using var provider = await StartAsync();
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);

        await PlaceAsync(provider, "SKU-1", 2);
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await provider.GetRequiredService<InventoryProgress>().WaitForAsync(1, Ct);

        Assert.Equal(1, relayed.Sent);
        Assert.Equal((1, 1), await CountAsync(provider));
    }

    [Fact]
    public async Task Two_orders_reserve_stock_twice_and_a_second_relay_cycle_sends_nothing_more()
    {
        await using var provider = await StartAsync();
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
        var relay = provider.GetRequiredService<OutboxRelay>();

        await PlaceAsync(provider, "SKU-1", 1);
        await PlaceAsync(provider, "SKU-2", 3);
        var first = await relay.RunOnceAsync(Ct);
        var second = await relay.RunOnceAsync(Ct);
        await provider.GetRequiredService<InventoryProgress>().WaitForAsync(2, Ct);

        Assert.Equal(2, first.Sent);
        Assert.Equal(0, second.Sent);
        Assert.Equal((2, 2), await CountAsync(provider));
    }

    [Fact]
    public async Task An_order_the_handler_refuses_stages_no_event()
    {
        await using var provider = await StartAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await PlaceAsync(provider, "SKU-1", 0));
        var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.Equal(0, relayed.Sent);
        Assert.Equal((0, 0), await CountAsync(provider));
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlEfCoreShopSampleTests(PostgresFixture database) : EfCoreShopSampleTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerEfCoreShopSampleTests(SqlServerFixture database) : EfCoreShopSampleTests(database);
