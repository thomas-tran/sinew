using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Sinew.Store.PostgreSql;

/// <summary>
/// The PostgreSQL schema of the message store. The script is idempotent: every statement is <c>IF NOT EXISTS</c> and a
/// version row records what was applied, so running it on every start is safe, including from several instances at once.
/// </summary>
public static partial class PostgreSqlSchema
{
    /// <summary>The schema version this package writes and expects.</summary>
    public const int CurrentVersion = 3;

    /// <summary>The default schema name.</summary>
    public const string DefaultSchema = "sinew";

    // The version row of the message store layout, read back to refuse a newer or a pre-release layout.
    private const string Component = "messaging";

    // The EF Core PostgreSQL store uses the same default schema and the same function and trigger names with a different layout, so a
    // schema belongs to one store. Each store stamps its own owner row and refuses a schema that holds the other's (ADR M15).
    private const string OwnerComponent = "store.npgsql";
    private const string EfCoreOwnerComponent = "store.efcore";

    // Serializes concurrent starters: two CREATE TABLE IF NOT EXISTS statements can still race on the catalog.
    private const long AdvisoryLockKey = 0x5149_4E45_5701;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,62}\z")]
    private static partial Regex IdentifierPattern();

    /// <summary>Checks that a schema name is a plain identifier, so it is safe to place in SQL.</summary>
    /// <param name="schema">The name.</param>
    /// <returns>The name, quoted for SQL.</returns>
    /// <exception cref="ArgumentException">The name is not a plain identifier.</exception>
    internal static string Quote(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!IdentifierPattern().IsMatch(schema))
        {
            throw new ArgumentException("The schema name must start with a letter or underscore and contain only letters, digits and underscores (at most 63 characters).", nameof(schema));
        }

        return "\"" + schema + "\"";
    }

    /// <summary>The DDL script for a schema, for review or for a migration tool. Safe to run repeatedly.</summary>
    /// <param name="schema">The schema name.</param>
    /// <returns>The script.</returns>
    public static string Script(string schema = DefaultSchema) => SqlAssets.Render(SqlAssets.SchemaScript, schema, Quote(schema));

    /// <summary>Creates or upgrades the schema. Safe to call on every start and from several instances at once.</summary>
    /// <param name="dataSource">The database.</param>
    /// <param name="schema">The schema name.</param>
    /// <param name="time">The clock for the applied-at timestamp.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">The database holds a newer schema version than this package knows, or the pre-release version 1 layout, which has no upgrade.</exception>
    public static async Task EnsureAsync(NpgsqlDataSource dataSource, string schema, TimeProvider time, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(time);
        var script = Script(schema);
        var s = Quote(schema);

        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
                {
                    lockCommand.Parameters.AddWithValue("key", AdvisoryLockKey);
                    await lockCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var create = new NpgsqlCommand(script, connection, transaction))
                {
                    await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var stamp = new NpgsqlCommand($"INSERT INTO {s}.schema_version (component, version, applied_at) VALUES ('{Component}', @version, @now), ('{OwnerComponent}', @version, @now) ON CONFLICT (component) DO NOTHING", connection, transaction))
                {
                    stamp.Parameters.AddWithValue("version", CurrentVersion);
                    stamp.Parameters.AddWithValue("now", time.GetUtcNow());
                    await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var other = new NpgsqlCommand($"SELECT count(*) FROM {s}.schema_version WHERE component = '{EfCoreOwnerComponent}'", connection, transaction))
                {
                    if ((long)(await other.ExecuteScalarAsync(ct).ConfigureAwait(false))! > 0)
                    {
                        // The script above ran in this transaction; leaving it uncommitted keeps the other store's trigger function as it was.
                        throw new InvalidOperationException($"The '{schema}' schema belongs to the Sinew EF Core store, whose tables and outbox trigger differ from this store's. Use a different schema name for the PostgreSQL store.");
                    }
                }

                using (var read = new NpgsqlCommand($"SELECT version FROM {s}.schema_version WHERE component = '{Component}'", connection, transaction))
                {
                    var found = (int)(await read.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                    if (found > CurrentVersion)
                    {
                        throw new InvalidOperationException($"The database has message store schema version {found}; this package supports up to {CurrentVersion}. Upgrade the package.");
                    }

                    if (found < CurrentVersion)
                    {
                        // Versions 1 (sequence assigned at insert) and 2 (message IDs as uuid) were development layouts that no release used.
                        // There is no upgrade script for them, and CREATE TABLE IF NOT EXISTS would silently keep the uuid columns.
                        throw new InvalidOperationException($"The database has message store schema version {found}, a pre-release layout that this package ({CurrentVersion}) cannot upgrade. Drop the '{schema}' schema and start again.");
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }
}
