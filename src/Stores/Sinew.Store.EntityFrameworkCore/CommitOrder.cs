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
internal sealed class PendingSequence(SqlServerDialect dialect)
{
    private readonly List<OutboxKey> _keys = [];

    public bool IsEmpty => _keys.Count == 0;

    public void Add(OutboxKey key) => _keys.Add(key);

    public void Remove(string tenant, string messageId) =>
        _keys.RemoveAll(k => k.Tenant == tenant && k.MessageId == messageId);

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

        Forget(assigned);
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

        Forget(assigned);
    }

    private IEnumerable<(int Start, int Count)> Chunks()
    {
        for (var start = 0; start < _keys.Count; start += SqlServerDialect.AssignChunkSize)
        {
            yield return (start, Math.Min(SqlServerDialect.AssignChunkSize, _keys.Count - start));
        }
    }

    // A key whose row was not found stays: its row may still be waiting for SaveChanges, and an update of an already-sequenced
    // row matches nothing (the step only touches rows without a sequence), so keeping a key is harmless.
    private void Forget(HashSet<int> assigned)
    {
        for (var i = _keys.Count - 1; i >= 0; i--)
        {
            if (assigned.Contains(i))
            {
                _keys.RemoveAt(i);
            }
        }
    }
}

/// <summary>Keeps the pending sequence step of each <see cref="DbContext"/>, for the commit interceptor to find.</summary>
internal static class CommitOrder
{
    // Weak, so a context that is disposed without committing takes its list with it.
    private static readonly ConditionalWeakTable<DbContext, PendingSequence> Table = [];

    public static PendingSequence For(DbContext context, SqlServerDialect dialect) =>
        Table.GetValue(context, _ => new PendingSequence(dialect));

    public static PendingSequence? Find(DbContext? context) =>
        context is not null && Table.TryGetValue(context, out var pending) && !pending.IsEmpty ? pending : null;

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

    private static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
}
