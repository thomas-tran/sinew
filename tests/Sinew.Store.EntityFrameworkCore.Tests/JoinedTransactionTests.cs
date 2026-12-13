using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>What the application sees: messages saved with its own SaveChanges, in its own transaction, on either provider.</summary>
public abstract class JoinedTransactionTests(ITestDatabase database)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static OutboxMessage Message(string key = "order-1", string? id = null) => new()
    {
        MessageId = id ?? Guid.CreateVersion7().ToString("D"),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        OrderingKey = key,
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[] { 1, 2, 3 },
        PayloadHash = new byte[] { 9 },
        DueAt = DateTimeOffset.UtcNow.AddMinutes(-1),
    };

    private static async Task<IReadOnlyList<ClaimedOutboxMessage>> ClaimAsync(TestEnvironment env, int batch = 100) =>
        await env.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, batch, Ttl), TestEnvironment.Ct);

    private static async Task<int> CountOrdersAsync(TestEnvironment env)
    {
        await using var scope = env.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TestDb>().Orders.CountAsync(TestEnvironment.Ct);
    }

    [Fact]
    public async Task Saving_the_context_commits_the_business_change_and_the_staged_message_together()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var message = Message();
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            db.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 2 });
            await env.Store.Join(db).StageAsync(message, TestEnvironment.Ct);

            Assert.Empty(await ClaimAsync(env)); // nothing is written before SaveChanges
            await db.SaveChangesAsync(TestEnvironment.Ct);
        }

        Assert.Equal(1, await CountOrdersAsync(env));
        Assert.Equal(message.MessageId, Assert.Single(await ClaimAsync(env)).Message.MessageId);
    }

    [Fact]
    public async Task Rolling_back_the_application_transaction_discards_the_business_change_and_the_staged_message()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(TestEnvironment.Ct);
            db.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU-1", Quantity = 2 });
            await env.Store.Join(db).StageAsync(Message(), TestEnvironment.Ct);
            await db.SaveChangesAsync(TestEnvironment.Ct);
            await transaction.RollbackAsync(TestEnvironment.Ct);
        }

        Assert.Equal(0, await CountOrdersAsync(env));
        Assert.Empty(await ClaimAsync(env));
    }

    [Fact]
    public async Task A_message_staged_but_never_saved_is_never_sent()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            await env.Store.Join(db).StageAsync(Message(), TestEnvironment.Ct);
        }

        Assert.Empty(await ClaimAsync(env));
    }

    [Fact]
    public async Task A_failing_business_save_leaves_no_message_behind()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var id = Guid.NewGuid();
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            db.Orders.Add(new Order { Id = id, Sku = "SKU-1", Quantity = 1 });
            await db.SaveChangesAsync(TestEnvironment.Ct);
        }

        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            db.Orders.Add(new Order { Id = id, Sku = "SKU-1", Quantity = 1 }); // duplicate key
            await env.Store.Join(db).StageAsync(Message(), TestEnvironment.Ct);
            await Assert.ThrowsAnyAsync<DbUpdateException>(async () => await db.SaveChangesAsync(TestEnvironment.Ct));
        }

        Assert.Empty(await ClaimAsync(env));
    }

    [Fact]
    public async Task Messages_of_one_unit_of_work_are_sent_in_staging_order_although_EF_Core_inserts_in_key_order()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var ids = Enumerable.Range(0, 8).Select(_ => Guid.CreateVersion7().ToString("D")).OrderByDescending(x => x, StringComparer.Ordinal).ToArray(); // staged in descending key order
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            var joined = env.Store.Join(db);
            foreach (var id in ids)
            {
                await joined.StageAsync(Message(id: id), TestEnvironment.Ct);
            }

            await db.SaveChangesAsync(TestEnvironment.Ct);
        }

        Assert.Equal(ids, (await ClaimAsync(env)).Select(c => c.Message.MessageId));
    }

    [Fact]
    public async Task Cancelling_a_message_that_is_not_saved_yet_forgets_it()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var kept = Message();
        var dropped = Message();
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            var joined = env.Store.Join(db);
            await joined.StageAsync(kept, TestEnvironment.Ct);
            await joined.StageAsync(dropped, TestEnvironment.Ct);

            Assert.True(await joined.CancelStagedAsync(dropped.MessageId, null, TestEnvironment.Ct));
            await db.SaveChangesAsync(TestEnvironment.Ct);
        }

        Assert.Equal(kept.MessageId, Assert.Single(await ClaimAsync(env)).Message.MessageId);
    }

    [Fact]
    public async Task The_synchronous_SaveChanges_path_commits_in_order_too()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var first = Message();
        var second = Message();
        await using var scopeA = env.Services.CreateAsyncScope();
        await using var scopeB = env.Services.CreateAsyncScope();
        var a = scopeA.ServiceProvider.GetRequiredService<TestDb>();
        var b = scopeB.ServiceProvider.GetRequiredService<TestDb>();
        await env.Store.Join(a).StageAsync(first, TestEnvironment.Ct);
        await env.Store.Join(b).StageAsync(second, TestEnvironment.Ct);

        b.SaveChanges();
        a.SaveChanges();

        Assert.Equal([second.MessageId, first.MessageId], (await ClaimAsync(env)).Select(c => c.Message.MessageId));
    }

    [Fact]
    public async Task Inbox_writes_on_a_joined_context_need_an_open_transaction()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var joined = env.Store.Join(scope.ServiceProvider.GetRequiredService<TestDb>());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await joined.RecordInboxAsync(new InboxEntry(null, "inventory", Guid.NewGuid().ToString("D"), new byte[] { 1 }), TestEnvironment.Ct));

        Assert.Contains("transaction", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_units_of_work_are_claimed_in_the_order_they_committed_and_none_is_lost()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        const int Units = 24;
        var committed = 0;
        var claims = new List<long>();

        var stagers = Enumerable.Range(0, Units).Select(_ => Task.Run(async () =>
        {
            await using var scope = env.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(TestEnvironment.Ct);
            db.Orders.Add(new Order { Id = Guid.NewGuid(), Sku = "SKU", Quantity = 1 });
            await env.Store.Join(db).StageAsync(Message(), TestEnvironment.Ct);
            await db.SaveChangesAsync(TestEnvironment.Ct);
            await transaction.CommitAsync(TestEnvironment.Ct);
            Interlocked.Increment(ref committed);
        }, TestEnvironment.Ct)).ToArray();

        // A relay polls while the stagers commit. Rows it sees later must never carry a lower sequence than rows it saw earlier.
        var relay = Task.Run(async () =>
        {
            while (claims.Count < Units)
            {
                foreach (var row in await ClaimAsync(env))
                {
                    claims.Add(row.Sequence);
                }

                if (stagers.All(s => s.IsCompleted) && Volatile.Read(ref committed) == Units && claims.Count == Units)
                {
                    break;
                }

                await Task.Yield();
            }
        }, TestEnvironment.Ct);

        await Task.WhenAll(stagers.Append(relay).ToArray());

        Assert.Equal(Units, claims.Count);
        Assert.Equal(claims.Order(), claims);
        Assert.Equal(Units, claims.Distinct().Count());
    }

    [Fact]
    public async Task A_relay_that_lost_its_lease_cannot_mark_rows_the_new_owner_adopted()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var env = await TestEnvironment.CreateAsync(database, time);
        var message = Message();
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            await env.Store.Join(db).StageAsync(message, TestEnvironment.Ct);
            await db.SaveChangesAsync(TestEnvironment.Ct);
        }

        var leases = env.Store.Leases;
        var a = await leases.TryAcquireAsync("relay:0", "relay-a", Ttl, TestEnvironment.Ct);
        var claimedByA = await env.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", a!.FencingToken, 10, Ttl), TestEnvironment.Ct);
        time.Advance(Ttl + TimeSpan.FromSeconds(1)); // relay A stalls past its lease
        var b = await leases.TryAcquireAsync("relay:0", "relay-b", Ttl, TestEnvironment.Ct);
        var adoptedByB = await env.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", b!.FencingToken, 10, Ttl), TestEnvironment.Ct);

        var lateMarkByA = await env.Store.MarkSentAsync([message.MessageId], a.FencingToken, TestEnvironment.Ct);
        var markByB = await env.Store.MarkSentAsync([message.MessageId], b.FencingToken, TestEnvironment.Ct);

        Assert.Single(claimedByA);
        Assert.Equal(message.MessageId, Assert.Single(adoptedByB).Message.MessageId);
        Assert.Equal(0, lateMarkByA);
        Assert.Equal(1, markByB);
        Assert.Empty(await env.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", b.FencingToken, 10, Ttl), TestEnvironment.Ct));
    }

    [Fact]
    public async Task Saga_keys_that_differ_only_in_case_are_different_instances()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var tx = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        SagaRecord Saga(string correlation) => new() { Key = new SagaKey(null, "checkout", correlation), Id = Guid.CreateVersion7(), Version = 0, State = new byte[] { 1 } };

        await tx.InsertSagaAsync(Saga("Order-1"), TestEnvironment.Ct);
        await tx.InsertSagaAsync(Saga("order-1"), TestEnvironment.Ct);

        Assert.NotNull(await tx.LoadSagaAsync(new SagaKey(null, "checkout", "Order-1"), TestEnvironment.Ct));
        Assert.NotNull(await tx.LoadSagaAsync(new SagaKey(null, "checkout", "order-1"), TestEnvironment.Ct));
    }

    [Fact]
    public async Task A_row_committed_without_a_sequence_stops_the_claim_with_a_message_that_names_the_cause()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using (var scope = env.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            // A plain INSERT outside the store. On PostgreSQL the trigger is switched off first; on SQL Server nothing runs the sequence step.
            // The schema name is a generated identifier, so building the text is safe here.
#pragma warning disable EF1002
            var id = Guid.CreateVersion7().ToString("D");
            if (database.Provider == EfCoreStoreProvider.PostgreSql)
            {
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{env.Schema}\".outbox DISABLE TRIGGER outbox_assign_sequence", TestEnvironment.Ct);
                await db.Database.ExecuteSqlRawAsync($"INSERT INTO \"{env.Schema}\".outbox (message_id, tenant, message_type, contract_version, destination, shard, envelope, payload, payload_hash, due_at) VALUES ('{id}', '', 't', 1, 'orders', 0, '\x7b7d'::bytea, '\x01'::bytea, '\x01'::bytea, '2020-01-01T00:00:00Z')", TestEnvironment.Ct);
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync($"INSERT INTO [{env.Schema}].outbox (message_id, tenant, message_type, contract_version, destination, shard, envelope, payload, payload_hash, due_at) VALUES ('{id}', '', 't', 1, 'orders', 0, 0x7b7d, 0x01, 0x01, '2020-01-01T00:00:00Z')", TestEnvironment.Ct);
            }
#pragma warning restore EF1002
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ClaimAsync(env));

        Assert.Contains("no sequence", failure.Message, StringComparison.Ordinal);
        await using var check = env.Services.CreateAsyncScope();
        var sql = "SELECT COUNT(*) AS \"Value\" FROM " + Quoted(env.Schema) + ".outbox WHERE claim_fence IS NOT NULL";
        var claimed = await check.ServiceProvider.GetRequiredService<TestDb>().Database.SqlQueryRaw<int>(sql).SingleAsync(TestEnvironment.Ct);
        Assert.Equal(0, claimed);
    }

    private string Quoted(string schema) => database.Provider == EfCoreStoreProvider.PostgreSql ? $"\"{schema}\"" : $"[{schema}]";
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJoinedTransactionTests(PostgresFixture database) : JoinedTransactionTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJoinedTransactionTests(SqlServerFixture database) : JoinedTransactionTests(database);
