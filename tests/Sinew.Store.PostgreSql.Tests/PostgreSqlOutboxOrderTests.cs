using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// Outbox ordering under real concurrency: sequence order must equal commit order, so a relay that claims while other
/// transactions are mid-flight never sends a later sequence before an earlier one.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOutboxOrderTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
    private NpgsqlDataSource _dataSource = null!;
    private PostgreSqlMessageStore _store = null!;
    private string _rawSchema = null!;
    private string QuotedSchema => PostgreSqlSchema.Quote(_rawSchema);

    public async ValueTask InitializeAsync()
    {
        _dataSource = postgres.CreateDataSource();
        _rawSchema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(_dataSource, _rawSchema, _time);
        _store = new PostgreSqlMessageStore(_dataSource, _time, new PostgreSqlStoreOptions { Schema = _rawSchema });
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    [Fact]
    public async Task Two_concurrent_transactions_of_one_key_are_sent_in_commit_order_and_sequence_never_goes_backwards()
    {
        using var guard = new CancellationTokenSource(Guard);
        var first = Message(shard: 0);
        var second = Message(shard: 0);
        await using var stagedFirst = await _store.BeginTransactionAsync(guard.Token);
        await using var stagedSecond = await _store.BeginTransactionAsync(guard.Token);
        await stagedFirst.StageAsync(first, guard.Token);
        await stagedSecond.StageAsync(second, guard.Token);

        await stagedSecond.CommitAsync(guard.Token);
        var beforeLateCommit = await Claim(guard.Token);
        await stagedFirst.CommitAsync(guard.Token);
        var afterLateCommit = await Claim(guard.Token);

        var sent = beforeLateCommit.Concat(afterLateCommit).ToList();
        Assert.Equal([second.MessageId, first.MessageId], sent.Select(c => c.Message.MessageId));
        Assert.True(sent[0].Sequence < sent[1].Sequence, $"Sequence went backwards: {sent[0].Sequence} then {sent[1].Sequence}.");
    }

    [Fact]
    public async Task Claims_made_while_many_transactions_stage_never_see_sequence_go_backwards_on_a_shard()
    {
        const int Stagers = 8;
        const int TransactionsPerStager = 40;
        using var guard = new CancellationTokenSource(Guard);
        var expected = new HashSet<string>();
        var expectedLock = new Lock();

        var stagers = Enumerable.Range(0, Stagers).Select(n => Task.Run(async () =>
        {
            for (var i = 0; i < TransactionsPerStager; i++)
            {
                await using var tx = await _store.BeginTransactionAsync(guard.Token);
                var ids = new List<string>();
                for (var m = 0; m < 1 + (i % 3); m++)
                {
                    var message = Message(shard: (n + m) % 2);
                    ids.Add(message.MessageId);
                    await tx.StageAsync(message, guard.Token);
                }

                await tx.CommitAsync(guard.Token);
                lock (expectedLock)
                {
                    expected.UnionWith(ids);
                }
            }
        }, guard.Token)).ToArray();

        var lastSequence = new long[2];
        var violations = new List<string>();
        var claimed = new HashSet<string>();
        var staging = Task.WhenAll(stagers);
        while (true)
        {
            var finished = staging.IsCompleted;
            foreach (var shard in new[] { 0, 1 })
            {
                var batch = await _store.ClaimOutboxAsync(new OutboxClaim(shard, "relay", 1, 25, TimeSpan.FromMinutes(5)), guard.Token);
                foreach (var row in batch)
                {
                    if (row.Sequence <= lastSequence[shard])
                    {
                        violations.Add($"shard {shard}: sequence {row.Sequence} claimed after {lastSequence[shard]}");
                    }

                    lastSequence[shard] = row.Sequence;
                    Assert.True(claimed.Add(row.Message.MessageId), "A row was claimed twice.");
                }
            }

            if (finished && claimed.Count == expected.Count)
            {
                break;
            }

            await Task.Yield();
        }

        await staging;
        Assert.Empty(violations);
        Assert.Equal(expected, claimed);
    }

    [Fact]
    public async Task Transactions_that_stage_on_shards_in_opposite_order_commit_without_deadlock()
    {
        using var guard = new CancellationTokenSource(Guard);

        var workers = Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                await using var tx = await _store.BeginTransactionAsync(guard.Token);
                var shards = n % 2 == 0 ? new[] { 0, 1 } : new[] { 1, 0 };
                foreach (var shard in shards)
                {
                    await tx.StageAsync(Message(shard), guard.Token);
                }

                await tx.CommitAsync(guard.Token);
            }
        }, guard.Token));

        await Task.WhenAll(workers);
        var total = (await Claim(guard.Token, shard: 0, batch: 1000)).Count + (await Claim(guard.Token, shard: 1, batch: 1000)).Count;
        Assert.Equal(6 * 25 * 2, total);
    }

    [Fact]
    public async Task Claim_fails_loudly_when_the_sequence_trigger_was_disabled_for_a_staged_row()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Execute($"ALTER TABLE {QuotedSchema}.outbox DISABLE TRIGGER outbox_assign_sequence", guard.Token);
        await using (var tx = await _store.BeginTransactionAsync(guard.Token))
        {
            await tx.StageAsync(Message(shard: 0), guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Claim(guard.Token));

        Assert.Contains("outbox_assign_sequence", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ensure_refuses_a_database_with_the_pre_release_version_1_layout()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Execute($"UPDATE {QuotedSchema}.schema_version SET version = 1 WHERE component = 'messaging'", guard.Token);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await PostgreSqlSchema.EnsureAsync(_dataSource, _rawSchema, _time, guard.Token));

        Assert.Contains("version 1", failure.Message, StringComparison.Ordinal);
    }

    private async Task Execute(string sql, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(ct);
    }

    private ValueTask<IReadOnlyList<ClaimedOutboxMessage>> Claim(CancellationToken ct, int shard = 0, int batch = 10) =>
        _store.ClaimOutboxAsync(new OutboxClaim(shard, "relay", 1, batch, TimeSpan.FromMinutes(5)), ct);

    private OutboxMessage Message(int shard) => new()
    {
        MessageId = Guid.CreateVersion7(_time.GetUtcNow()).ToString("D"),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        OrderingKey = "order-1",
        Shard = shard,
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[] { 1, 2, 3 },
        PayloadHash = PayloadHash.Compute([1, 2, 3]),
        DueAt = _time.GetUtcNow(),
    };
}
