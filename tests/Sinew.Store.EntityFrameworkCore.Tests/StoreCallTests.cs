using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>How the store treats a call before it reaches a database, on <see cref="FakeSqlServer"/>.</summary>
public sealed class StoreCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PurgeSagas_rejects_a_batch_size_below_one(int maxRecords)
    {
        await using var services = new FakeSqlServer().Services();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await services.GetRequiredService<EfCoreMessageStore<TestDb>>().PurgeSagasAsync(maxRecords, Ct));
    }

    [Fact]
    public async Task Settling_no_rows_does_not_open_a_connection()
    {
        var server = new FakeSqlServer();
        await using var services = server.Services();
        var store = services.GetRequiredService<EfCoreMessageStore<TestDb>>();
        var none = new List<ClaimedOutboxMessage>();

        var settled = new[]
        {
            await store.MarkSentAsync(new List<string>(), 1, Ct),
            await store.ReleaseOutboxAsync(new List<string>(), 1, "failure", Ct),
            await store.MarkSentAsync(none, 1, Ct),
            await store.ReleaseOutboxAsync(none, 1, "failure", Ct),
        };

        Assert.All(settled, count => Assert.Equal(0, count));
        Assert.Equal(0, server.Opens);
    }

    [Fact]
    public async Task Disposing_an_owned_transaction_releases_its_context_even_when_the_database_transaction_fails_to_dispose()
    {
        var server = new FakeSqlServer();
        await using var services = server.Services();
        var transaction = (EfCoreStoreTransaction<TestDb>)await services.GetRequiredService<EfCoreMessageStore<TestDb>>().BeginTransactionAsync(Ct);
        var context = transaction.Context;
        server.FailingDisposals = 1;

        await Assert.ThrowsAsync<TimeoutException>(async () => await transaction.DisposeAsync());

        Assert.Throws<ObjectDisposedException>(() => context.Orders.ToList());
    }

    [Fact]
    public async Task Cancelling_a_saved_message_outside_a_transaction_names_the_operation()
    {
        var server = new FakeSqlServer();
        await using var services = server.Services();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var transaction = services.GetRequiredService<EfCoreMessageStore<TestDb>>().Join(db);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await transaction.CancelStagedAsync("saved-earlier", null, Ct));

        Assert.Contains("cancel", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
