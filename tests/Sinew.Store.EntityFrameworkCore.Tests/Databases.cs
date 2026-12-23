using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Npgsql;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Sinew.Store.EntityFrameworkCore.Tests.PostgresFixture))]
[assembly: AssemblyFixture(typeof(Sinew.Store.EntityFrameworkCore.Tests.SqlServerFixture))]

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>A database the tests run against, and how to point a context at it.</summary>
public interface ITestDatabase
{
    /// <summary>The provider under test.</summary>
    EfCoreStoreProvider Provider { get; }

    /// <summary>Why the database cannot be used, or <see langword="null"/> when it can.</summary>
    string? Unavailable { get; }

    /// <summary>Points the options at the database.</summary>
    /// <param name="options">The options builder.</param>
    /// <returns>The same builder.</returns>
    DbContextOptionsBuilder Use(DbContextOptionsBuilder options);

    /// <summary>Creates an empty database on the same server, for tests whose schema name is fixed. It is dropped when the run ends.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Points an options builder at the new database.</returns>
    Task<Func<DbContextOptionsBuilder, DbContextOptionsBuilder>> CreateDatabaseAsync(System.Threading.CancellationToken ct);

    /// <summary>Names a database on the same server that does not exist, for tests that create it. It is dropped when the run ends.</summary>
    /// <returns>Points an options builder at the missing database.</returns>
    Func<DbContextOptionsBuilder, DbContextOptionsBuilder> NameMissingDatabase();
}

/// <summary>
/// One PostgreSQL container for the whole test assembly. The image tag is pinned so a new upstream release cannot change test
/// results. Needs a running Docker daemon; run without these tests using <c>--filter-not-trait "Category=Integration"</c>.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime, ITestDatabase
{
    /// <summary>The pinned image.</summary>
    public const string Image = "postgres:17.6-alpine";

    // Built in InitializeAsync, not in a field initializer: building the container already looks for a Docker endpoint and throws
    // where there is none, which would fail the assembly fixture and with it every test, including those that need no database.
    private PostgreSqlContainer? _container;

    /// <inheritdoc />
    public EfCoreStoreProvider Provider => EfCoreStoreProvider.PostgreSql;

    /// <inheritdoc />
    public string? Unavailable { get; private set; }

    /// <summary>The connection string of the container's default database.</summary>
    public string ConnectionString => _container!.GetConnectionString();

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        // Where Docker cannot run Linux containers (the Windows CI runner) the PostgreSQL tests are skipped with the cause, like the
        // SQL Server tests, and the tests that need no database still run.
        try
        {
            _container = new PostgreSqlBuilder(Image).Build();
            await _container.StartAsync();
        }
        catch (Exception e)
        {
            Unavailable = "The PostgreSQL container did not start (is Docker running Linux containers?): " + e.GetBaseException().Message;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <inheritdoc />
    public DbContextOptionsBuilder Use(DbContextOptionsBuilder options) => options.UseNpgsql(ConnectionString);

    /// <inheritdoc />
    public async Task<Func<DbContextOptionsBuilder, DbContextOptionsBuilder>> CreateDatabaseAsync(System.Threading.CancellationToken ct)
    {
        var name = "t_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = NpgsqlDataSource.Create(ConnectionString))
        await using (var create = admin.CreateCommand($"CREATE DATABASE {name}"))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
        return options => options.UseNpgsql(connectionString);
    }

    /// <inheritdoc />
    public Func<DbContextOptionsBuilder, DbContextOptionsBuilder> NameMissingDatabase()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "t_" + Guid.NewGuid().ToString("N")[..12] }.ConnectionString;
        return options => options.UseNpgsql(connectionString);
    }
}

/// <summary>
/// SQL Server for the whole test assembly, from one of two sources, checked in this order:
/// <list type="number">
/// <item><description><c>SINEW_TEST_SQLSERVER</c>: a connection string to a server you already run (LocalDB, Express, Developer, a
/// container you started). Nothing is installed or accepted on your behalf. A database of its own is created on the server for the run and dropped at the end.
/// Set <c>SINEW_TEST_SQLSERVER_RCSI=1</c> to turn on READ_COMMITTED_SNAPSHOT in it, as Azure SQL Database has it by default.</description></item>
/// <item><description><c>SINEW_ACCEPT_MSSQL_EULA=Y</c>: start the SQL Server container image with Testcontainers. The image runs only
/// with <c>ACCEPT_EULA=Y</c>, which is acceptance of the SQL Server licence terms (the Developer edition is licensed for development and test use).
/// The repository does not accept them for you: set the variable only if you have read and accept them.</description></item>
/// </list>
/// With neither set, the SQL Server tests are skipped, and the skip message says why.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime, ITestDatabase
{
    /// <summary>The pinned image, used only when <c>SINEW_ACCEPT_MSSQL_EULA=Y</c>.</summary>
    public const string Image = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";

    private MsSqlContainer? _container;
    private string? _server;
    private string? _database;
    private readonly List<string> _created = [];

    /// <inheritdoc />
    public EfCoreStoreProvider Provider => EfCoreStoreProvider.SqlServer;

    /// <inheritdoc />
    public string? Unavailable { get; private set; }

    private string ConnectionString => _database ?? throw new InvalidOperationException("SQL Server is not available.");

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("SINEW_TEST_SQLSERVER") is { Length: > 0 } given)
        {
            _server = given;
        }
        else if (Environment.GetEnvironmentVariable("SINEW_ACCEPT_MSSQL_EULA") == "Y")
        {
            _container = new MsSqlBuilder(Image).Build();
            await _container.StartAsync();
            _server = _container.GetConnectionString();
        }
        else
        {
            Unavailable = "No SQL Server to test against. Set SINEW_TEST_SQLSERVER to a connection string, or set SINEW_ACCEPT_MSSQL_EULA=Y to start the SQL Server container (which accepts the SQL Server licence terms for you).";
            return;
        }

        _database = await CreateNamedDatabaseAsync(default);
        if (Environment.GetEnvironmentVariable("SINEW_TEST_SQLSERVER_RCSI") == "1")
        {
            await ExecuteAsync(_server, $"ALTER DATABASE [{new SqlConnectionStringBuilder(_database).InitialCatalog}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        foreach (var database in _created)
        {
            var name = new SqlConnectionStringBuilder(database).InitialCatalog;
            await ExecuteAsync(_server!, $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <inheritdoc />
    public DbContextOptionsBuilder Use(DbContextOptionsBuilder options) => options.UseSqlServer(ConnectionString);

    /// <inheritdoc />
    public async Task<Func<DbContextOptionsBuilder, DbContextOptionsBuilder>> CreateDatabaseAsync(System.Threading.CancellationToken ct)
    {
        var connectionString = await CreateNamedDatabaseAsync(ct);
        return options => options.UseSqlServer(connectionString);
    }

    /// <inheritdoc />
    public Func<DbContextOptionsBuilder, DbContextOptionsBuilder> NameMissingDatabase()
    {
        var connectionString = NewDatabaseName();
        return options => options.UseSqlServer(connectionString);
    }

    private async Task<string> CreateNamedDatabaseAsync(System.Threading.CancellationToken ct)
    {
        var connectionString = NewDatabaseName();
        await ExecuteAsync(_server!, $"CREATE DATABASE [{new SqlConnectionStringBuilder(connectionString).InitialCatalog}]", ct);
        return connectionString;
    }

    private string NewDatabaseName()
    {
        var connectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = "sinew_" + Guid.NewGuid().ToString("N")[..12] }.ConnectionString;
        lock (_created)
        {
            _created.Add(connectionString);
        }

        return connectionString;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, System.Threading.CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
