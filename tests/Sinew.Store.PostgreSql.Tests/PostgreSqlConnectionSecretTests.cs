using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// Gate 3 for the PostgreSQL store: when the database refuses the credentials, the exception that reaches the caller, and so the
/// relay's log line and the health check, must not carry the password. Npgsql builds these messages; this pins that behaviour
/// for the version in use, so an upgrade that starts echoing the connection string fails here.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlConnectionSecretTests(PostgresFixture postgres)
{
    // Not a real credential: it exists only so the test can look for it in the exception text.
    private const string WrongPassword = "pw-Zk93-not-the-real-one";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PostgreSqlMessageStore StoreWithWrongPassword(out NpgsqlDataSource source)
    {
        var builder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Password = WrongPassword, Pooling = false };
        source = NpgsqlDataSource.Create(builder.ConnectionString);
        return new PostgreSqlMessageStore(source, TimeProvider.System, new PostgreSqlStoreOptions { Schema = PostgresFixture.NewSchema() });
    }

    private static void AssertNoSecret(Exception failure)
    {
        // ToString covers the message, the inner exceptions and the stack, which is what a logger writes.
        Assert.DoesNotContain(WrongPassword, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_that_the_database_refuses_throws_without_the_password_in_the_exception()
    {
        var store = StoreWithWrongPassword(out var source);
        await using var _ = source;

        var failure = await Assert.ThrowsAnyAsync<Exception>(async () => await store.BeginTransactionAsync(Ct));

        Assert.IsType<PostgresException>(failure);
        AssertNoSecret(failure);
    }

    [Fact]
    public async Task A_relay_on_a_store_that_the_database_refuses_throws_without_the_password_in_the_exception()
    {
        var store = StoreWithWrongPassword(out var source);
        await using var _ = source;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        await using var broker = new InMemoryTransport("memory", time);
        var relay = new OutboxRelay(store, broker, time, new RelayOptions { Instance = "relay-a" });

        var failure = await Assert.ThrowsAnyAsync<Exception>(async () => await relay.RunOnceAsync(Ct));

        AssertNoSecret(failure);
    }
}
