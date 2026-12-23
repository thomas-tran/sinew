using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>The statements of the outbox runbook, run against what the relay really parks.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOutboxRepairTests(PostgresFixture postgres)
{
    [Fact]
    public async Task A_parked_row_is_repaired_with_the_runbook_statement_released_and_sent()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var schema = PostgresFixture.NewSchema();
        await using var dataSource = postgres.CreateDataSource();
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, ct);
        var store = new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = schema });
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time);
        services.AddSinewMessaging(m =>
        {
            m.ServiceName = "shop";
            m.UseInMemoryStore();
            m.UseInMemoryTransport();
            m.ConfigureRelay(relay => relay.UnreadableRows = UnreadableRowPolicy.Quarantine);
        });
        services.AddSingleton<IMessageStore>(store);
        await using var provider = services.BuildServiceProvider();
        var relay = provider.GetRequiredService<OutboxRelay>();
        var quarantine = provider.GetRequiredService<QuarantineService>();

        // The damage: the closing brace is gone.
        const string damaged = """{"specversion":"1.0","id":"m-1","source":"shop","type":"shop.order-placed","time":"2026-12-23T10:00:00.000Z","datacontenttype":"application/json","sinewenvversion":"1" """;
        await using (var tx = await store.BeginTransactionAsync(ct))
        {
            await tx.StageAsync(new OutboxMessage
            {
                MessageId = "m-1",
                MessageType = "shop.order-placed",
                ContractVersion = 1,
                Destination = "orders",
                Topic = "Zürich",
                Envelope = Encoding.UTF8.GetBytes(damaged),
                Payload = new byte[] { 1, 2, 3 },
                PayloadHash = new byte[16],
                DueAt = time.GetUtcNow(),
            }, ct);
            await tx.CommitAsync(ct);
        }

        Assert.Equal(1, (await relay.RunOnceAsync(ct)).Parked);
        var id = Assert.Single(await quarantine.ListAsync(ct: ct)).Entry.QuarantineId;

        await using (var inspect = dataSource.CreateCommand(
            $"SELECT encode(decode(convert_from(envelope, 'UTF8')::jsonb ->> 'envelope', 'base64'), 'escape') FROM {schema}.quarantine WHERE quarantine_id = @id"))
        {
            inspect.Parameters.AddWithValue("id", id);
            Assert.Equal(damaged, await inspect.ExecuteScalarAsync(ct));
        }

        await using (var repair = dataSource.CreateCommand($$"""
            UPDATE {{schema}}.quarantine
            SET envelope = convert_to(jsonb_set(convert_from(envelope, 'UTF8')::jsonb, '{envelope}',
                    to_jsonb(encode(convert_to(@header, 'UTF8'), 'base64')))::text, 'UTF8')
            WHERE quarantine_id = @id AND status = 0
            """))
        {
            repair.Parameters.AddWithValue("header", damaged + "}");
            repair.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await repair.ExecuteNonQueryAsync(ct));
        }

        Assert.Equal(ReplayOutcome.Released, await quarantine.ReplayAsync(id, "operator", ct));
        Assert.Equal(1, (await relay.RunOnceAsync(ct)).Sent);
    }
}
