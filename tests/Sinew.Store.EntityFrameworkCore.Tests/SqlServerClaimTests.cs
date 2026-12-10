using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// Concurrent claims skip only the rows another claim will take if every claim locks rows through the same index. A claim that
/// scans the clustered index and sorts keeps locks on rows it does not take, and claims on the index seek then skip them too.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlServerClaimTests(SqlServerFixture database)
{
    [Fact]
    public async Task Every_plan_compiled_for_concurrent_claims_seeks_the_ready_index_without_a_sort()
    {
        // Which plan the optimizer picks varies from one new table to the next (the first in a process tends to get the seek), so the
        // case drains several, each in its own schema.
        var plans = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            plans.AddRange(await DrainConcurrentlyAsync());
        }

        Assert.NotEmpty(plans);
        Assert.All(plans, plan =>
        {
            Assert.Contains("Index=\"[outbox_ready]\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
        });
    }

    private async Task<List<string>> DrainConcurrentlyAsync()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        await using var env = await TestEnvironment.CreateAsync(database, time);
        await using (var tx = await env.Store.BeginTransactionAsync(TestEnvironment.Ct))
        {
            for (var i = 0; i < 120; i++)
            {
                await tx.StageAsync(Message(time), TestEnvironment.Ct);
            }

            await tx.CommitAsync(TestEnvironment.Ct);
        }

        // Claims that start together compile the statement at the same time, and it is compiled again as the shard drains; each
        // compilation can pick its own plan.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(
            async () =>
            {
                while ((await env.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-" + n, 1, 7, TimeSpan.FromMinutes(5)), TestEnvironment.Ct)).Count > 0)
                {
                }
            },
            TestEnvironment.Ct)));

        return await ClaimPlansAsync(env);
    }

    private static OutboxMessage Message(TimeProvider time) => new()
    {
        MessageId = Guid.CreateVersion7(time.GetUtcNow()).ToString(),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        OrderingKey = "order-1",
        Shard = 0,
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[] { 1, 2, 3 },
        PayloadHash = PayloadHash.Compute(new byte[] { 1, 2, 3 }),
        DueAt = time.GetUtcNow(),
    };

    private static async Task<List<string>> ClaimPlansAsync(TestEnvironment env)
    {
        await using var scope = env.Services.CreateAsyncScope();
        var connection = (SqlConnection)scope.ServiceProvider.GetRequiredService<TestDb>().Database.GetDbConnection();
        await connection.OpenAsync(TestEnvironment.Ct);
        await using var command = new SqlCommand("""
            SELECT CAST(plans.query_plan AS nvarchar(max))
            FROM sys.dm_exec_query_stats AS stats
            CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS batch
            CROSS APPLY sys.dm_exec_text_query_plan(stats.plan_handle, stats.statement_start_offset, stats.statement_end_offset) AS plans
            WHERE CHARINDEX(@claim, batch.text) > 0
              AND CHARINDEX(N'UPDATE due', SUBSTRING(batch.text, stats.statement_start_offset / 2 + 1, 4000)) > 0
            """, connection);
        command.Parameters.AddWithValue("claim", "[" + env.Schema + "].outbox WITH (UPDLOCK");
        var plans = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestEnvironment.Ct);
        while (await reader.ReadAsync(TestEnvironment.Ct))
        {
            plans.Add(reader.GetString(0));
        }

        return plans;
    }
}
