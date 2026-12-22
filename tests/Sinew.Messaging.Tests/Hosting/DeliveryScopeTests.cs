using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>Which DI scope a handler runs in, and who disposes it.</summary>
public class DeliveryScopeTests
{
    [Fact]
    public async Task The_scope_a_transaction_offers_is_used_and_left_to_the_transaction()
    {
        await using var provider = Provider();
        await using var transactionScope = provider.CreateAsyncScope();
        var expected = transactionScope.ServiceProvider.GetRequiredService<Tracked>();

        Tracked used;
        await using (var scope = DeliveryScope.For(new ScopedTransaction(transactionScope.ServiceProvider), Scopes(provider)))
        {
            used = scope.Services.GetRequiredService<Tracked>();
        }

        Assert.Same(expected, used);
        Assert.False(used.Disposed);
    }

    [Fact]
    public async Task A_transaction_that_offers_no_scope_gets_a_new_one_that_ends_with_the_delivery() =>
        await AssertOwnScopeAsync(new ScopedTransaction(null));

    [Fact]
    public async Task A_store_without_the_capability_gets_a_new_scope() => await AssertOwnScopeAsync(new Transaction());

    [Fact]
    public async Task A_consumer_without_a_store_gets_a_new_scope() => await AssertOwnScopeAsync(null);

    private static async Task AssertOwnScopeAsync(IStoreTransaction? transaction)
    {
        await using var provider = Provider();
        Tracked first;
        Tracked second;
        await using (var scope = DeliveryScope.For(transaction, Scopes(provider)))
        {
            first = scope.Services.GetRequiredService<Tracked>();
            Assert.False(first.Disposed);
        }

        await using (var scope = DeliveryScope.For(transaction, Scopes(provider)))
        {
            second = scope.Services.GetRequiredService<Tracked>();
        }

        Assert.NotSame(first, second);
        Assert.True(first.Disposed);
    }

    private static ServiceProvider Provider() => new ServiceCollection().AddScoped<Tracked>().BuildServiceProvider(validateScopes: true);

    private static IServiceScopeFactory Scopes(ServiceProvider provider) => provider.GetRequiredService<IServiceScopeFactory>();

    private sealed class Tracked : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class ScopedTransaction(IServiceProvider? services) : Transaction, IScopedStoreTransaction
    {
        public IServiceProvider? Services => services;
    }

    private class Transaction : IStoreTransaction
    {
        public ValueTask StageAsync(OutboxMessage message, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask CommitAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => default;
    }
}
