using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Sinew.Messaging;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Samples that the PostgreSQL store guide page includes. <see cref="PostgreSqlSamplesTests"/> runs them against a real database.</summary>
internal static class PostgreSqlSamples
{
    #region open-store
    // Run EnsureAsync at every start. The script is idempotent and safe when several instances start at once.
    public static async Task<(NpgsqlDataSource DataSource, PostgreSqlMessageStore Store)> OpenStoreAsync(string connectionString, TimeProvider time, CancellationToken ct)
    {
        var dataSource = NpgsqlDataSource.Create(connectionString);
        await PostgreSqlSchema.EnsureAsync(dataSource, "sinew", time, ct);
        return (dataSource, new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = "sinew" }));
    }
    #endregion open-store

    #region join-transaction
    // Staged messages commit with your own writes when you join the transaction you already opened.
    public static async Task PlaceOrderAsync(NpgsqlDataSource dataSource, PostgreSqlMessageStore store, MessageStager stager, Ping order, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Run your INSERT statements with this connection and this transaction here.
        await stager.StageAsync(store.Join(connection, transaction), order, null, ct);

        await transaction.CommitAsync(ct);
    }
    #endregion join-transaction
}
