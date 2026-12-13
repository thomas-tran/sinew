using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// A consumer's transaction lives as long as its handler. What a write locks until then must not be wider than the one message, saga or
/// record it writes, or every handler of a consumer would wait for the one before it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlServerLockScopeTests(SqlServerFixture database)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Recording_different_messages_of_one_consumer_in_two_open_transactions_does_not_wait()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var first = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await using var second = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await first.RecordInboxAsync(new InboxEntry(null, "inventory", "m-1", new byte[] { 1 }), TestEnvironment.Ct);

        var recorded = await second.RecordInboxAsync(new InboxEntry(null, "inventory", "m-2", new byte[] { 1 }), TestEnvironment.Ct).AsTask().WaitAsync(Wait, TestEnvironment.Ct);

        Assert.Equal(InboxOutcome.Recorded, recorded);
    }

    [Fact]
    public async Task Inserting_different_sagas_of_one_type_in_two_open_transactions_does_not_wait()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var first = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await using var second = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await first.InsertSagaAsync(Saga("a"), TestEnvironment.Ct);

        await second.InsertSagaAsync(Saga("b"), TestEnvironment.Ct).AsTask().WaitAsync(Wait, TestEnvironment.Ct);
    }

    [Fact]
    public async Task Quarantining_different_messages_of_one_consumer_in_two_open_transactions_does_not_wait()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var first = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await using var second = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await ((IQuarantineTransaction)first).AddQuarantineAsync(Entry("q-1", "m-1"), TestEnvironment.Ct);

        var added = await ((IQuarantineTransaction)second).AddQuarantineAsync(Entry("q-2", "m-2"), TestEnvironment.Ct).AsTask().WaitAsync(Wait, TestEnvironment.Ct);

        Assert.True(added);
    }

    [Fact]
    public async Task The_same_message_recorded_in_a_second_open_transaction_waits_for_the_first_and_is_then_a_duplicate()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var first = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await using var second = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await first.RecordInboxAsync(new InboxEntry(null, "inventory", "m-1", new byte[] { 1 }), TestEnvironment.Ct);

        var waiting = second.RecordInboxAsync(new InboxEntry(null, "inventory", "m-1", new byte[] { 1 }), TestEnvironment.Ct).AsTask();
        await Assert.ThrowsAsync<TimeoutException>(async () => await waiting.WaitAsync(TimeSpan.FromMilliseconds(500), TestEnvironment.Ct));
        await first.CommitAsync(TestEnvironment.Ct);

        Assert.Equal(InboxOutcome.Duplicate, await waiting.WaitAsync(Wait, TestEnvironment.Ct));
    }

    [Fact]
    public async Task Retention_deletes_the_expired_keys_on_both_sides_of_a_key_being_recorded_without_waiting()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var env = await TestEnvironment.CreateAsync(database, time);
        foreach (var id in new[] { "m-1", "m-3" })
        {
            await using var old = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
            await old.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), TestEnvironment.Ct);
            await old.CommitAsync(TestEnvironment.Ct);
        }

        time.Advance(TimeSpan.FromHours(2));
        await using var open = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await open.RecordInboxAsync(new InboxEntry(null, "inventory", "m-2", new byte[] { 1 }), TestEnvironment.Ct);

        var deleted = await env.Store.DeleteInboxAsync(TimeSpan.FromHours(1), 10, TestEnvironment.Ct).AsTask().WaitAsync(Wait, TestEnvironment.Ct);

        Assert.Equal(2, deleted);
    }

    private static SagaRecord Saga(string correlation) => new()
    {
        Key = new SagaKey(null, "checkout", correlation),
        Id = Guid.CreateVersion7(),
        Version = 0,
        State = new byte[] { 1 },
    };

    private static QuarantineEntry Entry(string id, string messageId) => new()
    {
        QuarantineId = id,
        Consumer = "inventory",
        MessageId = messageId,
        Reason = "NoHandler",
        Description = "No handler for OrderPlaced.",
        DeliveryCount = 1,
        Envelope = new byte[] { 9 },
        Payload = new byte[] { 1 },
    };
}
