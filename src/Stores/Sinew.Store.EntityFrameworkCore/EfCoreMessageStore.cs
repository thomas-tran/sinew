using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// The message store over the application's <typeparamref name="TContext"/>, on SQL Server or PostgreSQL. It takes its connection
/// from a context resolved in a scope of its own, so the connection string, pooling and interceptors are the application's.
/// <see cref="Join"/> makes staged messages part of the application's own <c>SaveChanges</c>; every other operation (claims for the
/// relay, leases, consumer transactions) runs as SQL on its own connection.
/// </summary>
/// <remarks>
/// Raw SQL on the connection, not LINQ, for the store's own writes: EF Core's retrying execution strategy refuses queries and saves
/// inside a user-started transaction unless the whole transaction runs in a delegate, and a store transaction is held open across calls.
/// Every time-dependent decision uses the <see cref="TimeProvider"/> the store was created with, passed as a parameter.
/// </remarks>
/// <typeparam name="TContext">The application's context type. Its model must call <see cref="SinewModelBuilderExtensions.AddSinewMessaging"/>.</typeparam>
public sealed class EfCoreMessageStore<TContext> : IMessageStore, ILeaseStore, IRetentionStore, IOutboxBacklogStore, IStoreClock, IOutboxQuarantineStore
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly bool _sharesContext;

    // Derived from the model on first use. Two threads may both derive it; the result is the same immutable value.
    private StoreDialect? _dialect;

    /// <summary>Creates a store.</summary>
    /// <param name="scopes">Creates the scopes in which <typeparamref name="TContext"/> is resolved.</param>
    /// <param name="time">The clock.</param>
    public EfCoreMessageStore(IServiceScopeFactory scopes, TimeProvider time)
        : this(scopes, time, new EfCoreStoreOptions())
    {
    }

    /// <summary>Creates a store with settings.</summary>
    /// <param name="scopes">Creates the scopes in which <typeparamref name="TContext"/> is resolved.</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">The settings, read once here.</param>
    public EfCoreMessageStore(IServiceScopeFactory scopes, TimeProvider time, EfCoreStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        _sharesContext = options.ShareContextWithHandlers;
        _scopes = scopes;
        _time = time;
    }

    /// <inheritdoc />
    public ILeaseStore Leases => this;

    /// <inheritdoc />
    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => await BeginOwnedAsync(ct).ConfigureAwait(false);

    private async ValueTask<EfCoreStoreTransaction<TContext>> BeginOwnedAsync(CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        try
        {
            var context = scope.ServiceProvider.GetRequiredService<TContext>();
            var dialect = DialectOf(context);
            var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            return new EfCoreStoreTransaction<TContext>(dialect, _time, context, scope, transaction) { Services = _sharesContext ? scope.ServiceProvider : null };
        }
        catch
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Joins the application's context, so staged messages are saved by its next <c>SaveChanges</c> in the same database transaction
    /// as its business changes. Nothing is written until then. The returned object never commits, rolls back or disposes anything.
    /// Pass it to <see cref="StoreTransactionAccessor.Use"/> to make <c>PublishAsync</c> stage into it.
    /// </summary>
    /// <param name="context">The context that holds the business changes.</param>
    /// <returns>A transaction view over the context.</returns>
    /// <exception cref="InvalidOperationException">The context does not map the Sinew tables, or on SQL Server it was not configured with <c>UseSinewMessaging()</c>.</exception>
    public EfCoreStoreTransaction<TContext> Join(TContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var dialect = DialectOf(context);
        if (dialect.AssignsSequenceAtCommit)
        {
            CommitOrder.RequireInterceptor(context);

            // EF Core runs a SaveChanges that issues one command (or only the outbox inserts) without a transaction. Without a
            // transaction there is no commit for the interceptor to hook, and the rows would have no sequence. Always asks EF Core
            // for its own transaction around every SaveChanges of this context instance.
            context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        }

        return new EfCoreStoreTransaction<TContext>(dialect, _time, context, scope: null, owned: null);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var now = _time.GetUtcNow();
        return await RunAsync((dialect, connection) => dialect.ClaimAsync(connection, claim, now, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        return await RunAsync(
            (dialect, connection) => UpdateByIdsAsync(connection, messageIds, count => dialect.Counted(dialect.MarkSent(count)), command => command.With("fence", DbType.Int64, fence).WithTime("sent", now), ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        return await RunAsync(
            (dialect, connection) => UpdateByIdsAsync(connection, messageIds, count => dialect.Counted(dialect.Release(count)), command => command.With("fence", DbType.Int64, fence).WithTime("now", now).With("failure", DbType.String, failure), ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        return await RunAsync(
            (dialect, connection) => UpdateBySequenceAsync(connection, rows, count => dialect.Counted(dialect.MarkSentBySequence(count)), command => command.With("fence", DbType.Int64, fence).WithTime("sent", now), ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        return await RunAsync(
            (dialect, connection) => UpdateBySequenceAsync(connection, rows, count => dialect.Counted(dialect.ReleaseBySequence(count)), command => command.With("fence", DbType.Int64, fence).WithTime("now", now).With("failure", DbType.String, failure), ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        var now = _time.GetUtcNow();
        return await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.Counted(dialect.PurgeSagas)).WithTime("now", now).With("max", DbType.Int32, maxRecords);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(dialect => dialect.DeleteSentOutbox, minAge, maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(dialect => dialect.DeleteInbox, minAge, maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(dialect => dialect.DeleteResolvedQuarantine, minAge, maxRows, ct);

    /// <inheritdoc />
    public async ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        var now = _time.GetUtcNow();
        return await RunAsync(async (dialect, connection) =>
        {
            // Retention calls this on every store. A database created by 1.0 has no receipt table until the script runs again.
            var exists = Db.Command(connection, null, dialect.TableExists("receipt"));
            await using (exists.ConfigureAwait(false))
            {
                if (!Convert.ToBoolean(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture))
                {
                    return 0;
                }
            }

            var delete = Db.Command(connection, null, dialect.Counted(dialect.DeleteExpiredReceipts)).WithTime("now", now).With("max", DbType.Int32, maxRows);
            await using (delete.ConfigureAwait(false))
            {
                return await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct) =>
        await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.StoreTime);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(ct).ConfigureAwait(false);
                    return reader.GetFieldValue<DateTimeOffset>(0);
                }
            }
        }, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        return await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.OutboxBacklog).WithTime("now", now);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(ct).ConfigureAwait(false);

                    // count(*) is a bigint on PostgreSQL and an int on SQL Server.
                    return new OutboxBacklog(Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
                }
            }
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        var transaction = await BeginOwnedAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (!await transaction.RemoveClaimedAsync(row.Sequence, fence, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (!await transaction.AddQuarantineAsync(entry, ct).ConfigureAwait(false)
            && !await transaction.AddQuarantineAsync(entry with { MessageId = null }, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The quarantine record was not written, so the outbox row stays where it is.");
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<OutboxReleaseOutcome> ReleaseQuarantinedOutboxAsync(string quarantineId, OutboxMessage message, string releasedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var transaction = await BeginOwnedAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (!await transaction.ResolveQuarantineAsync(quarantineId, QuarantineStatus.Replayed, releasedBy, null, ct).ConfigureAwait(false))
        {
            return OutboxReleaseOutcome.NotActive;
        }

        if (await transaction.OutboxHoldsAsync(message.Tenant, message.MessageId, ct).ConfigureAwait(false))
        {
            return OutboxReleaseOutcome.MessageIdInUse;
        }

        await transaction.StageAsync(message, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return OutboxReleaseOutcome.Released;
    }

    // The cutoff comes from the store's clock and is passed as a parameter, like every other time decision. A row is deleted only when
    // strictly older than the cutoff, so a row exactly at the age is kept.
    private async ValueTask<int> DeleteOlderThanAsync(Func<StoreDialect, string> statement, TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minAge, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        var cutoff = _time.GetUtcNow() - minAge;
        return await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.Counted(statement(dialect))).WithTime("cutoff", cutoff).With("max", DbType.Int32, maxRows);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var now = _time.GetUtcNow();
        var fence = await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.AcquireLease)
                .With("resource", DbType.String, resource)
                .With("owner", DbType.String, owner)
                .WithTime("expires", now + ttl)
                .WithTime("now", now);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        return fence is long token ? new Lease(resource, owner, token, now + ttl) : null;
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var now = _time.GetUtcNow();
        var renewed = await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.Counted(dialect.RenewLease))
                .With("resource", DbType.String, lease.Resource)
                .With("owner", DbType.String, lease.Owner)
                .With("fence", DbType.Int64, lease.FencingToken)
                .WithTime("expires", now + ttl)
                .WithTime("now", now);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        return renewed == 1 ? lease with { ExpiresAt = now + ttl } : null;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var now = _time.GetUtcNow();
        await RunAsync(async (dialect, connection) =>
        {
            var command = Db.Command(connection, null, dialect.Counted(dialect.ReleaseLease))
                .With("resource", DbType.String, lease.Resource)
                .With("owner", DbType.String, lease.Owner)
                .With("fence", DbType.Int64, lease.FencingToken)
                .WithTime("now", now);
            await using (command.ConfigureAwait(false))
            {
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static Task<int> UpdateByIdsAsync(DbConnection connection, IReadOnlyList<string> ids, Func<int, string> statement, Func<DbCommand, DbCommand> addValues, CancellationToken ct) =>
        UpdateInChunksAsync(connection, ids.Count, statement, (command, i) => command.With("id" + i.Local, DbType.String, ids[i.Global]), addValues, ct);

    private static Task<int> UpdateBySequenceAsync(DbConnection connection, IReadOnlyList<ClaimedOutboxMessage> rows, Func<int, string> statement, Func<DbCommand, DbCommand> addValues, CancellationToken ct) =>
        UpdateInChunksAsync(connection, rows.Count, statement, (command, i) => command.With("sequence" + i.Local, DbType.Int64, rows[i.Global].Sequence), addValues, ct);

    private static async Task<int> UpdateInChunksAsync(
        DbConnection connection, int total, Func<int, string> statement, Action<DbCommand, (int Local, int Global)> addKey, Func<DbCommand, DbCommand> addValues, CancellationToken ct)
    {
        var updated = 0;
        foreach (var (start, count) in StoreDialect.Chunks(total))
        {
            var command = addValues(Db.Command(connection, null, statement(count)));
            for (var i = 0; i < count; i++)
            {
                addKey(command, (i, start + i));
            }

            await using (command.ConfigureAwait(false))
            {
                updated += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        return updated;
    }

    // Runs one statement or short batch on a connection from a context of its own, then disposes the scope, which closes the connection.
    private async ValueTask<T> RunAsync<T>(Func<StoreDialect, DbConnection, Task<T>> work, CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<TContext>();
            var dialect = DialectOf(context);
            await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            return await work(dialect, context.Database.GetDbConnection()).ConfigureAwait(false);
        }
    }

    private StoreDialect DialectOf(DbContext context) => _dialect ??= ModelInfo.DialectOf(context);
}
