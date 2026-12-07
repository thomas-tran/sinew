using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// A rough, repeatable measurement of what ordering costs the producer: committed staging transactions per second at several
/// concurrency levels. Not a benchmark (one run, no warm-up statistics, container on the developer's machine); it only
/// shows the order of magnitude and how it scales. Run it with <c>--explicit only</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStagingCostTests(PostgresFixture postgres)
{
    [Theory(Explicit = true)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task Staging_throughput_for_single_message_transactions(int concurrency)
    {
        const int TransactionsPerWorker = 300;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        await using var dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { MaxPoolSize = 64 }.ConnectionString);
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, TestContext.Current.CancellationToken);
        var store = new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = schema });
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        await StageOne(store, time, guard.Token);
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < TransactionsPerWorker; i++)
            {
                await StageOne(store, time, guard.Token);
            }
        }, guard.Token)));
        clock.Stop();

        var total = concurrency * TransactionsPerWorker;
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"staging concurrency={concurrency} transactions={total} elapsed_ms={clock.ElapsedMilliseconds} per_second={total / clock.Elapsed.TotalSeconds:F0}");
    }

    private static async Task StageOne(PostgreSqlMessageStore store, TimeProvider time, CancellationToken ct)
    {
        await using var tx = await store.BeginTransactionAsync(ct);
        await tx.StageAsync(
            new OutboxMessage
            {
                MessageId = Guid.CreateVersion7(time.GetUtcNow()).ToString("D"),
                MessageType = "orders.order-placed",
                ContractVersion = 1,
                Destination = "orders",
                OrderingKey = "order-1",
                Shard = 0,
                Envelope = new byte[] { 123, 125 },
                Payload = new byte[] { 1, 2, 3 },
                PayloadHash = PayloadHash.Compute([1, 2, 3]),
                DueAt = time.GetUtcNow(),
            },
            ct);
        await tx.CommitAsync(ct);
    }
}
