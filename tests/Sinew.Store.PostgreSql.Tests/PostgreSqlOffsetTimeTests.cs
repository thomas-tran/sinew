using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>A caller's <see cref="DateTimeOffset"/> may carry any offset. Npgsql writes only offset zero, so the store converts to UTC before it writes.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOffsetTimeTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Offset = TimeSpan.FromHours(10);

    private async Task<(NpgsqlDataSource Source, PostgreSqlMessageStore Store, FakeTimeProvider Time)> StartAsync()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 1, 0, 0, TimeSpan.Zero));
        var source = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(source, schema, time, Ct);
        return (source, new PostgreSqlMessageStore(source, time, new PostgreSqlStoreOptions { Schema = schema }), time);
    }

    [Fact]
    public async Task A_message_due_at_a_time_with_an_offset_is_staged_and_due_at_that_instant()
    {
        var (source, store, time) = await StartAsync();
        await using var _ = source;
        var due = time.GetUtcNow().AddMinutes(5).ToOffset(Offset);
        await using (var tx = await store.BeginTransactionAsync(Ct))
        {
            await tx.StageAsync(Message(due), Ct);
            await tx.CommitAsync(Ct);
        }

        var claim = new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30));
        Assert.Empty(await store.ClaimOutboxAsync(claim, Ct));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(await store.ClaimOutboxAsync(claim, Ct));
    }

    [Fact]
    public async Task A_recurring_schedule_whose_first_due_time_has_an_offset_is_synced()
    {
        var (source, store, time) = await StartAsync();
        await using var _ = source;
        var firstDue = time.GetUtcNow().AddMinutes(5).ToOffset(Offset);

        await using var tx = await store.BeginTransactionAsync(Ct);
        var record = await ((IRecurringTransaction)tx).SyncRecurringAsync("rebuild", "every 1m", firstDue, Ct);

        Assert.Equal(firstDue.UtcDateTime, record.NextDue.UtcDateTime);
    }

    [Fact]
    public async Task A_recurring_schedule_advanced_to_times_with_an_offset_is_stored_as_the_same_instants()
    {
        var (source, store, time) = await StartAsync();
        await using var _ = source;
        var firstDue = time.GetUtcNow();
        await using var tx = await store.BeginTransactionAsync(Ct);
        var recurring = (IRecurringTransaction)tx;
        var created = await recurring.SyncRecurringAsync("rebuild", "every 1m", firstDue, Ct);
        var next = firstDue.AddMinutes(1).ToOffset(Offset);
        var fired = firstDue.ToOffset(Offset);

        Assert.True(await recurring.AdvanceRecurringAsync("rebuild", created.Version, next, fired, Ct));

        var read = (await recurring.SyncRecurringAsync("rebuild", "every 1m", firstDue, Ct));
        Assert.Equal(next.UtcDateTime, read.NextDue.UtcDateTime);
        Assert.Equal(fired.UtcDateTime, read.LastFiredDue?.UtcDateTime);
    }

    [Fact]
    public async Task A_saga_completed_at_times_with_an_offset_is_stored_and_read_back_as_the_same_instants()
    {
        var (source, store, time) = await StartAsync();
        await using var _ = source;
        var key = new SagaKey(null, "checkout", "order-1");
        var completed = time.GetUtcNow().ToOffset(Offset);
        var purge = completed.AddDays(7);
        await using (var tx = await store.BeginTransactionAsync(Ct))
        {
            await tx.InsertSagaAsync(new SagaRecord { Key = key, Id = Guid.CreateVersion7(), Version = 0, State = new byte[] { 1 } }, Ct);
            await tx.CommitAsync(Ct);
        }

        await using (var tx = await store.BeginTransactionAsync(Ct))
        {
            var loaded = await tx.LoadSagaAsync(key, Ct) ?? throw new InvalidOperationException("The saga is missing.");
            await tx.UpdateSagaAsync(loaded with { Status = SagaStatus.Completed, CompletedAt = completed, PurgeAfter = purge }, loaded.Version, Ct);
            await tx.CommitAsync(Ct);
        }

        await using var read = await store.BeginTransactionAsync(Ct);
        var stored = await read.LoadSagaAsync(key, Ct);
        Assert.Equal(completed.UtcDateTime, stored?.CompletedAt?.UtcDateTime);
        Assert.Equal(purge.UtcDateTime, stored?.PurgeAfter?.UtcDateTime);
    }

    private static OutboxMessage Message(DateTimeOffset dueAt) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        OrderingKey = "order-1",
        Shard = 0,
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[] { 1, 2, 3 },
        PayloadHash = PayloadHash.Compute(new byte[] { 1, 2, 3 }),
        DueAt = dueAt,
    };
}
