using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace OutboxShop;

/// <summary>The first-start recipe of the documentation for the PostgreSQL store.</summary>
public static class FirstStart
{
    // #region create-database
    public static async Task CreateDatabaseAsync(string connectionString, CancellationToken ct)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database!;

        // A connection needs an existing database; every PostgreSQL server has "postgres". Not pooled, because it is used once.
        var server = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(ct);

        await using var find = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", connection);
        find.Parameters.AddWithValue("name", name);
        if ((bool)(await find.ExecuteScalarAsync(ct))!)
        {
            return;
        }

        try
        {
            // CREATE DATABASE takes no parameters and cannot run in a transaction, so the name is quoted here.
            using var quote = new NpgsqlCommandBuilder();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {quote.QuoteIdentifier(name)}", connection);
            await create.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
        {
            // Another instance created it after the check.
        }
    }
    // #endregion create-database

    // #region run-service
    public static async Task RunAsync(string connectionString, string[] args, CancellationToken ct)
    {
        await using var database = NpgsqlDataSource.Create(connectionString);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddShop(database);
        using var host = builder.Build();

        var migrate = args.Contains("--migrate");
        if (migrate || builder.Environment.IsDevelopment())
        {
            await CreateDatabaseAsync(connectionString, ct);
            await ShopDatabase.EnsureAsync(database, host.Services.GetRequiredService<TimeProvider>(), ct);
        }

        // The deployment step ends here. In production the instances start without it and need no right to create anything.
        if (!migrate)
        {
            await host.RunAsync(ct);
        }
    }
    // #endregion run-service

    // #region grant-runtime-role
    /// <summary>What the role that runs the service needs. The role that ran the migration owns the tables and grants it.</summary>
    public static string GrantScript(string role) => $"""
        GRANT USAGE ON SCHEMA {ShopDatabase.Schema} TO {role};
        GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {ShopDatabase.Schema} TO {role};
        GRANT USAGE ON ALL SEQUENCES IN SCHEMA {ShopDatabase.Schema} TO {role};
        """;
    // #endregion grant-runtime-role
}
