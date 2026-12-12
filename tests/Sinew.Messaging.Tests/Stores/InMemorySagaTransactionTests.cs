using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.Stores;

/// <summary>A transaction sees its own saga writes, as it does on a database: a saga can be inserted and then updated, or updated twice, before commit.</summary>
public class InMemorySagaTransactionTests
{
    private static readonly SagaKey Key = new(null, "order", "o-1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SagaRecord Record(byte state, int version = 0) => new() { Key = Key, Id = Guid.NewGuid(), Version = version, State = new[] { state } };

    private static async Task<SagaRecord> CommittedAsync(InMemoryMessageStore store)
    {
        await using var tx = await store.BeginTransactionAsync(Ct);
        var record = await tx.LoadSagaAsync(Key, Ct);
        await tx.CommitAsync(Ct);
        return record!;
    }

    [Fact]
    public async Task A_saga_inserted_and_then_updated_in_one_transaction_commits_the_update()
    {
        var store = new InMemoryMessageStore(new FakeTimeProvider());
        await using (var tx = await store.BeginTransactionAsync(Ct))
        {
            var inserted = Record(1);
            await tx.InsertSagaAsync(inserted, Ct);
            await tx.UpdateSagaAsync(inserted with { State = new byte[] { 2 } }, 0, Ct);
            await tx.CommitAsync(Ct);
        }

        var stored = await CommittedAsync(store);
        Assert.Equal(1, stored.Version);
        Assert.Equal(new byte[] { 2 }, stored.State.ToArray());
    }

    [Fact]
    public async Task A_saga_updated_twice_in_one_transaction_commits_the_second_update_one_version_on()
    {
        var store = new InMemoryMessageStore(new FakeTimeProvider());
        await using (var setup = await store.BeginTransactionAsync(Ct))
        {
            await setup.InsertSagaAsync(Record(1), Ct);
            await setup.CommitAsync(Ct);
        }

        await using (var tx = await store.BeginTransactionAsync(Ct))
        {
            var loaded = (await tx.LoadSagaAsync(Key, Ct))!;
            await tx.UpdateSagaAsync(loaded with { State = new byte[] { 2 } }, 0, Ct);
            await tx.UpdateSagaAsync(loaded with { State = new byte[] { 3 } }, 1, Ct);
            await tx.CommitAsync(Ct);
        }

        var stored = await CommittedAsync(store);
        Assert.Equal(2, stored.Version);
        Assert.Equal(new byte[] { 3 }, stored.State.ToArray());
    }

    [Fact]
    public async Task A_second_update_with_the_wrong_version_still_conflicts()
    {
        var store = new InMemoryMessageStore(new FakeTimeProvider());
        await using (var setup = await store.BeginTransactionAsync(Ct))
        {
            await setup.InsertSagaAsync(Record(1), Ct);
            await setup.CommitAsync(Ct);
        }

        await using var tx = await store.BeginTransactionAsync(Ct);
        var loaded = (await tx.LoadSagaAsync(Key, Ct))!;
        await tx.UpdateSagaAsync(loaded with { State = new byte[] { 2 } }, 0, Ct);

        await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.UpdateSagaAsync(loaded with { State = new byte[] { 3 } }, 0, Ct));
    }

    [Fact]
    public async Task A_transaction_that_updated_twice_conflicts_at_commit_when_another_committed_first()
    {
        var store = new InMemoryMessageStore(new FakeTimeProvider());
        await using (var setup = await store.BeginTransactionAsync(Ct))
        {
            await setup.InsertSagaAsync(Record(1), Ct);
            await setup.CommitAsync(Ct);
        }

        await using var slow = await store.BeginTransactionAsync(Ct);
        var loaded = (await slow.LoadSagaAsync(Key, Ct))!;
        await slow.UpdateSagaAsync(loaded with { State = new byte[] { 2 } }, 0, Ct);
        await slow.UpdateSagaAsync(loaded with { State = new byte[] { 3 } }, 1, Ct);
        await using (var fast = await store.BeginTransactionAsync(Ct))
        {
            await fast.UpdateSagaAsync(loaded with { State = new byte[] { 9 } }, 0, Ct);
            await fast.CommitAsync(Ct);
        }

        await Assert.ThrowsAsync<SagaConflictException>(async () => await slow.CommitAsync(Ct));
    }
}
