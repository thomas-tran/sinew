using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>The primary key of a staged outbox row.</summary>
internal readonly record struct OutboxKey(string Tenant, string MessageId);

/// <summary>
/// The outbox rows one unit of work has staged and that have no sequence yet, and the step that gives them one just before
/// COMMIT. Only SQL Server needs this (PostgreSQL's trigger does it inside the database). The list is the identity of "this
/// transaction's rows": nothing else in the table says which uncommitted rows belong to the committing transaction.
/// </summary>
/// <remarks>
/// A key stays in the list until its transaction has committed: a COMMIT can fail after the step ran (the step's update is then
/// rolled back with the transaction), and a retried save inserts the same rows again, which need the step again.
/// </remarks>
internal sealed class PendingSequence(SqlServerDialect dialect, int lease = 0)
{
    private readonly List<OutboxKey> _keys = [];
    private HashSet<OutboxKey> _sequenced = [];
    private int _lease = lease;

    public bool IsEmpty => _keys.Count == 0;

    public void Add(OutboxKey key) => _keys.Add(key);

    public void Remove(string tenant, string messageId) =>
        _keys.RemoveAll(k => k.Tenant == tenant && k.MessageId == messageId);

    // A pooled context keeps its entry across leases, and the application's state from an earlier lease is gone by the next.
    public void Lease(int lease)
    {
        if (lease == _lease)
        {
            return;
        }

        _lease = lease;
        _keys.Clear();
        _sequenced = [];
    }

    public async ValueTask AssignAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        var assigned = new HashSet<int>();
        foreach (var (start, count) in Chunks())
        {
            var command = dialect.BuildAssign(connection, transaction, _keys, start, count);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        assigned.Add(start + reader.GetInt32(0));
                    }
                }
            }
        }

        _sequenced = Keys(assigned);
    }

    public void Assign(DbConnection connection, DbTransaction transaction)
    {
        var assigned = new HashSet<int>();
        foreach (var (start, count) in Chunks())
        {
            using var command = dialect.BuildAssign(connection, transaction, _keys, start, count);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                assigned.Add(start + reader.GetInt32(0));
            }
        }

        _sequenced = Keys(assigned);
    }

    public void Committed(DbContext context)
    {
        _keys.RemoveAll(_sequenced.Contains);
        _sequenced = [];
        ForgetUnsaved(context);
    }

    public void RolledBack(DbContext context)
    {
        _sequenced = [];
        ForgetUnsaved(context);
    }

    private HashSet<OutboxKey> Keys(HashSet<int> positions) => _keys.Where((_, i) => positions.Contains(i)).ToHashSet();

    private IEnumerable<(int Start, int Count)> Chunks()
    {
        for (var start = 0; start < _keys.Count; start += SqlServerDialect.AssignChunkSize)
        {
            yield return (start, Math.Min(SqlServerDialect.AssignChunkSize, _keys.Count - start));
        }
    }

    // What is left was not sequenced by this commit. Its row is still to be saved if the context tracks it as added; otherwise the
    // save failed and the application dropped the row, or its transaction was rolled back, and no later commit will find it.
    private void ForgetUnsaved(DbContext context)
    {
        if (_keys.Count == 0)
        {
            return;
        }

        var added = context.ChangeTracker.Entries<OutboxRow>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => new OutboxKey(e.Entity.Tenant, e.Entity.MessageId))
            .ToHashSet();
        _keys.RemoveAll(k => !added.Contains(k));
    }
}

/// <summary>Keeps the pending sequence step of each <see cref="DbContext"/>, for the commit interceptor to find.</summary>
internal static class CommitOrder
{
    // Weak, so a context that is disposed takes its list with it.
    private static readonly ConditionalWeakTable<DbContext, PendingSequence> Table = [];

    public static PendingSequence For(DbContext context, SqlServerDialect dialect)
    {
        var pending = Table.GetValue(context, _ => new PendingSequence(dialect, context.ContextId.Lease));
        pending.Lease(context.ContextId.Lease);
        return pending;
    }

    public static PendingSequence? Find(DbContext? context)
    {
        if (context is null || !Table.TryGetValue(context, out var pending))
        {
            return null;
        }

        pending.Lease(context.ContextId.Lease);
        return pending.IsEmpty ? null : pending;
    }

    /// <summary>Fails a join on SQL Server when the context cannot run the sequence step at commit, instead of staging rows that would never be sent.</summary>
    public static void RequireInterceptor(DbContext context)
    {
        var registered = context.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()?.Interceptors?.OfType<CommitOrderInterceptor>().Any() == true;
        if (!registered)
        {
            throw new InvalidOperationException($"{context.GetType().Name} is not configured for the Sinew outbox on SQL Server. Call UseSinewMessaging() on its DbContextOptionsBuilder, for example options.UseSqlServer(connectionString).UseSinewMessaging(). Without it nothing assigns sequence numbers when the transaction commits, and the relay would stop at the first staged row.");
        }
    }
}

/// <summary>
/// Runs the sequence step of <see cref="PendingSequence"/> when EF Core is about to commit a transaction, for the context that
/// staged the rows. This is the SQL Server counterpart of the PostgreSQL deferred trigger: the last statement before COMMIT.
/// </summary>
internal sealed class CommitOrderInterceptor : DbTransactionInterceptor
{
    public static CommitOrderInterceptor Instance { get; } = new();

    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        CommitOrder.Find(eventData.Context)?.Assign(Connection(transaction), transaction);
        return result;
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (CommitOrder.Find(eventData.Context) is { } pending)
        {
            await pending.AssignAsync(Connection(transaction), transaction, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        CommitOrder.Find(eventData.Context)?.Committed(eventData.Context!);

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        CommitOrder.Find(eventData.Context)?.RolledBack(eventData.Context!);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }

    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
}
