using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// A store transaction is held open across calls, which a retrying execution strategy refuses for the application's own reads and
/// saves. The documentation states the limit; these tests keep it true.
/// </summary>
public sealed class ExecutionStrategyTests
{
    private static ServiceProvider Services(bool retrying)
    {
        var server = new FakeSqlServer();
        var services = new ServiceCollection();
        services.AddSingleton(new TestSchema("sinew"));
        services.AddDbContext<TestDb>(options => options
            .UseSqlServer(server.CreateConnection(), sql => { if (retrying) { sql.EnableRetryOnFailure(); } })
            .UseSinewMessaging()
            .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>());
        services.AddSingleton(sp => new EfCoreMessageStore<TestDb>(sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System));
        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public async Task A_handler_save_through_the_owned_context_is_refused_when_the_context_retries_on_failure()
    {
        await using var services = Services(retrying: true);
        await using var transaction = await services.GetRequiredService<EfCoreMessageStore<TestDb>>().BeginTransactionAsync(TestContext.Current.CancellationToken);
        var context = ((EfCoreStoreTransaction<TestDb>)transaction).Context;
        context.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 1 });

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await context.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_handler_save_through_the_owned_context_works_without_a_retrying_strategy()
    {
        await using var services = Services(retrying: false);
        await using var transaction = await services.GetRequiredService<EfCoreMessageStore<TestDb>>().BeginTransactionAsync(TestContext.Current.CancellationToken);
        var context = ((EfCoreStoreTransaction<TestDb>)transaction).Context;
        context.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 1 });

        Assert.Equal(1, await context.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
