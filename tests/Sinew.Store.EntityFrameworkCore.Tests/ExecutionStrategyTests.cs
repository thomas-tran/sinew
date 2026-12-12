using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// A store transaction is held open across calls, which a retrying execution strategy refuses for the application's own reads and
/// saves. The documentation states the limit; these tests keep it true.
/// </summary>
public sealed class ExecutionStrategyTests
{
    [Fact]
    public async Task A_handler_save_through_the_owned_context_is_refused_when_the_context_retries_on_failure()
    {
        await using var services = new FakeSqlServer().Services(retrying: true);
        await using var transaction = await services.GetRequiredService<EfCoreMessageStore<TestDb>>().BeginTransactionAsync(TestContext.Current.CancellationToken);
        var context = ((EfCoreStoreTransaction<TestDb>)transaction).Context;
        context.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 1 });

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await context.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_handler_save_through_the_owned_context_works_without_a_retrying_strategy()
    {
        await using var services = new FakeSqlServer().Services();
        await using var transaction = await services.GetRequiredService<EfCoreMessageStore<TestDb>>().BeginTransactionAsync(TestContext.Current.CancellationToken);
        var context = ((EfCoreStoreTransaction<TestDb>)transaction).Context;
        context.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 1 });

        Assert.Equal(1, await context.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
