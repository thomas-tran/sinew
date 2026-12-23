using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Testing.Conformance;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>Runs the store conformance kit against the EF Core store's own transactions (the form consumers use), each case in its own schema.</summary>
public abstract class OwnedConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : StoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Runs the same kit with every transaction in the joined form: staged messages go to the application's change tracker and are
/// written by SaveChanges inside a transaction the application began, and it commits through EF Core, as application code does.
/// </summary>
public abstract class JoinedConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : StoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return new JoinedStore(_environment);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>An <see cref="IMessageStore"/> whose transactions are the application's: a context, an EF transaction and a joined store transaction.</summary>
internal sealed class JoinedStore(TestEnvironment environment) : IMessageStore
{
    public ILeaseStore Leases => environment.Store.Leases;

    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        var scope = environment.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var transaction = await db.Database.BeginTransactionAsync(ct);
        return new AppTransaction(scope, db, transaction, environment.Store.Join(db));
    }

    public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => environment.Store.ClaimOutboxAsync(claim, ct);

    public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => environment.Store.MarkSentAsync(messageIds, fence, ct);

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => environment.Store.ReleaseOutboxAsync(messageIds, fence, failure, ct);

    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct) => environment.Store.MarkSentAsync(rows, fence, ct);

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct) => environment.Store.ReleaseOutboxAsync(rows, fence, failure, ct);

    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => environment.Store.PurgeSagasAsync(maxRecords, ct);

    private sealed class AppTransaction(AsyncServiceScope scope, TestDb db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, IStoreTransaction joined) : IStoreTransaction
    {
        public ValueTask StageAsync(OutboxMessage message, CancellationToken ct) => joined.StageAsync(message, ct);

        public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => joined.CancelStagedAsync(messageId, tenant, ct);

        public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct) => joined.RecordInboxAsync(entry, ct);

        public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => joined.LoadSagaAsync(key, ct);

        public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => joined.InsertSagaAsync(record, ct);

        public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct) => joined.UpdateSagaAsync(record, expectedVersion, ct);

        public async ValueTask CommitAsync(CancellationToken ct)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await scope.DisposeAsync();
        }
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlOwnedConformance(PostgresFixture database) : OwnedConformance(database);

[Trait("Category", "Integration")]
public sealed class PostgreSqlJoinedConformance(PostgresFixture database) : JoinedConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerOwnedConformance(SqlServerFixture database) : OwnedConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerJoinedConformance(SqlServerFixture database) : JoinedConformance(database);

/// <summary>Runs the quarantine kit against the EF Core store's own transactions (the form a consumer uses to park a rejected message).</summary>
public abstract class OwnedQuarantineConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : QuarantineStoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Runs the outbox quarantine kit against the EF Core store.</summary>
public abstract class OwnedOutboxQuarantineConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : OutboxQuarantineStoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Runs the idempotency receipt kit against the EF Core store.</summary>
public abstract class OwnedReceiptConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : ReceiptStoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Runs the recurring schedule kit against the EF Core store.</summary>
public abstract class OwnedRecurringConformance(ITestDatabase database, Action<IServiceCollection>? configure = null) : RecurringStoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time, configure);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Runs the retention and backlog kit against the EF Core store.</summary>
public abstract class OwnedRetentionConformance(ITestDatabase database) : RetentionStoreConformanceTests
{
    private TestEnvironment? _environment;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _environment = await TestEnvironment.CreateAsync(database, time);
        return _environment.Store;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlOwnedQuarantineConformance(PostgresFixture database) : OwnedQuarantineConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerOwnedQuarantineConformance(SqlServerFixture database) : OwnedQuarantineConformance(database);

[Trait("Category", "Integration")]
public sealed class PostgreSqlOutboxQuarantineConformance(PostgresFixture database) : OwnedOutboxQuarantineConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerOutboxQuarantineConformance(SqlServerFixture database) : OwnedOutboxQuarantineConformance(database);

[Trait("Category", "Integration")]
public sealed class PostgreSqlReceiptConformance(PostgresFixture database) : OwnedReceiptConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerReceiptConformance(SqlServerFixture database) : OwnedReceiptConformance(database);

[Trait("Category", "Integration")]
public sealed class PostgreSqlRecurringConformance(PostgresFixture database) : OwnedRecurringConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerRecurringConformance(SqlServerFixture database) : OwnedRecurringConformance(database);

[Trait("Category", "Integration")]
public sealed class PostgreSqlOwnedRetentionConformance(PostgresFixture database) : OwnedRetentionConformance(database);

[Trait("Category", "Integration")]
public sealed class SqlServerOwnedRetentionConformance(SqlServerFixture database) : OwnedRetentionConformance(database);

/// <summary>
/// A server or login that sets NOCOUNT ON makes ExecuteNonQuery return -1 instead of the row count. The store must not read a count to
/// decide what happened, so the kit runs again on connections that have it on.
/// </summary>
internal static class NoCount
{
    public static void On(IServiceCollection services) => services.AddDbContext<TestDb>(options => options.AddInterceptors(new NoCountInterceptor()));

    private sealed class NoCountInterceptor : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SET NOCOUNT ON";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SET NOCOUNT ON";
            command.ExecuteNonQuery();
        }
    }
}

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountOwnedConformance(SqlServerFixture database) : OwnedConformance(database, NoCount.On);

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountJoinedConformance(SqlServerFixture database) : JoinedConformance(database, NoCount.On);

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountQuarantineConformance(SqlServerFixture database) : OwnedQuarantineConformance(database, NoCount.On);

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountOutboxQuarantineConformance(SqlServerFixture database) : OwnedOutboxQuarantineConformance(database, NoCount.On);

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountReceiptConformance(SqlServerFixture database) : OwnedReceiptConformance(database, NoCount.On);

[Trait("Category", "Integration")]
public sealed class SqlServerNoCountRecurringConformance(SqlServerFixture database) : OwnedRecurringConformance(database, NoCount.On);
