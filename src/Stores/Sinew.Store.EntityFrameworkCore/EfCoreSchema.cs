using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// The database schema of the EF Core message store. The script is idempotent: every statement checks for the object first and a
/// version row records what was applied, so running it on every start is safe, including from several instances at once.
/// </summary>
public static class EfCoreSchema
{
    /// <summary>The schema version this package writes and expects.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The default schema name.</summary>
    public const string DefaultSchema = "sinew";

    /// <summary>
    /// The DDL script for a provider and schema, for review, for a migration tool or for <c>migrationBuilder.Sql</c>. Safe to run
    /// repeatedly. It does not record the schema version; <see cref="EnsureAsync"/> does.
    /// </summary>
    /// <param name="provider">The database provider.</param>
    /// <param name="schema">The schema name, the same one passed to <see cref="SinewModelBuilderExtensions.AddSinewMessaging"/>.</param>
    /// <returns>The script.</returns>
    public static string Script(EfCoreStoreProvider provider, string schema = DefaultSchema)
    {
        StoreDialect.ValidateSchema(schema);
        return StoreDialect.For(provider, schema).Script();
    }

    /// <summary>
    /// Creates the tables if they do not exist and records the schema version, in one transaction on the context's connection. The
    /// provider and the schema come from the context's model, so the DDL always matches what <see cref="SinewModelBuilderExtensions.AddSinewMessaging"/> mapped.
    /// Safe to call on every start and from several instances at once. The login needs permission to create objects.
    /// </summary>
    /// <param name="context">A context whose model calls <c>AddSinewMessaging</c>.</param>
    /// <param name="time">The clock for the applied-at timestamp.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">The database holds a newer schema version than this package knows.</exception>
    public static async Task EnsureAsync(DbContext context, TimeProvider time, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(time);
        var dialect = ModelInfo.DialectOf(context);

        await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var connection = context.Database.GetDbConnection();
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var gate = dialect.SchemaLock(connection, transaction);
                await using (gate.ConfigureAwait(false))
                {
                    await gate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // Before the script: it cannot run on the other store's layout, and its own error would hide the reason.
                if (await IsOwnedByAdoStoreAsync(connection, transaction, dialect, ct).ConfigureAwait(false))
                {
                    throw AdoOwned(dialect);
                }

                var create = Db.Command(connection, transaction, dialect.Script());
                await using (create.ConfigureAwait(false))
                {
                    await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var stamp = Db.Command(connection, transaction, dialect.StampVersion).With("version", DbType.Int32, CurrentVersion).WithTime("now", time.GetUtcNow());
                await using (stamp.ConfigureAwait(false))
                {
                    await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // The two stores take different locks, so the other store can have created the schema since the check above. The script ran in this
                // transaction; leaving it uncommitted keeps the other store's trigger function as it was.
                if (await IsOwnedByAdoStoreAsync(connection, transaction, dialect, ct).ConfigureAwait(false))
                {
                    throw AdoOwned(dialect);
                }

                var read = Db.Command(connection, transaction, dialect.ReadVersion);
                await using (read.ConfigureAwait(false))
                {
                    var found = (int)(await read.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                    if (found > CurrentVersion)
                    {
                        throw new InvalidOperationException($"The database has message store schema version {found}; this package supports up to {CurrentVersion}. Upgrade the package.");
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> IsOwnedByAdoStoreAsync(DbConnection connection, DbTransaction transaction, StoreDialect dialect, CancellationToken ct)
    {
        var exists = Db.Command(connection, transaction, dialect.TableExists("schema_version"));
        await using (exists.ConfigureAwait(false))
        {
            if (!Convert.ToBoolean(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture))
            {
                return false;
            }
        }

        var count = Db.Command(connection, transaction, dialect.CountAdoOwner);
        await using (count.ConfigureAwait(false))
        {
            return Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        }
    }

    private static InvalidOperationException AdoOwned(StoreDialect dialect) =>
        new($"The '{dialect.Schema}' schema belongs to the Sinew PostgreSQL store (Sinew.Store.PostgreSql), whose tables and outbox trigger differ from this store's. Use a different schema name for the EF Core store.");
}
