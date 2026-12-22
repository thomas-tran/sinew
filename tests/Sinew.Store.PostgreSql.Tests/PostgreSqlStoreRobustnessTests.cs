using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

[Trait("Category", "Integration")]
public sealed class PostgreSqlStoreRobustnessTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(NpgsqlDataSource Source, PostgreSqlMessageStore Store, string Schema)> StartAsync()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 1, 0, 0, TimeSpan.Zero));
        var source = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(source, schema, time, Ct);
        return (source, new PostgreSqlMessageStore(source, time, new PostgreSqlStoreOptions { Schema = schema }), schema);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PurgeReceipts_rejects_a_batch_size_below_one(int maxRecords)
    {
        var (source, store, _) = await StartAsync();
        await using var _ = source;
        await using var tx = await store.BeginTransactionAsync(Ct);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await ((IReceiptTransaction)tx).PurgeReceiptsAsync(maxRecords, Ct));
    }

    [Fact]
    public async Task The_store_reads_the_clock_of_the_server_and_not_its_own()
    {
        var (source, store, _) = await StartAsync();
        await using var _ = source;

        // The store's own clock is fixed in the past; the server's is the container's. The tolerance is below the smallest step between time zones.
        var time = await ((IStoreClock)store).GetStoreTimeAsync(Ct);

        Assert.InRange(time, DateTimeOffset.UtcNow.AddMinutes(-14), DateTimeOffset.UtcNow.AddMinutes(14));
    }

    [Fact]
    public async Task A_claim_that_cannot_read_a_row_leaves_no_row_claimed()
    {
        var (source, store, schema) = await StartAsync();
        await using var _ = source;
        await using (var connection = await source.OpenConnectionAsync(Ct))
        {
            await using var insert = new NpgsqlCommand(
                $"SET session_replication_role = replica; INSERT INTO {schema}.outbox (message_id, tenant, message_type, contract_version, destination, shard, envelope, payload, payload_hash, due_at) VALUES ('m-1', '', 't', 1, 'orders', 0, '\\x7b7d', '\\x01', '\\x01', '2020-01-01T00:00:00Z')",
                connection);
            await insert.ExecuteNonQueryAsync(Ct);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(10)), Ct));

        Assert.Contains("no sequence", failure.Message, StringComparison.Ordinal);
        await using var check = source.CreateCommand($"SELECT claim_fence IS NULL FROM {schema}.outbox WHERE message_id = 'm-1'");
        Assert.True((bool)(await check.ExecuteScalarAsync(Ct))!);
    }
}
