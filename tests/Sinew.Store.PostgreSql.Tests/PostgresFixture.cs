using System;
using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Sinew.Store.PostgreSql.Tests.PostgresFixture))]

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// One PostgreSQL container for the whole test assembly. The image tag is pinned so a new upstream release cannot change test
/// results. Needs a running Docker daemon; run without these tests using <c>--filter-not-trait "Category=Integration"</c>.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>The pinned image.</summary>
    public const string Image = "postgres:17.6-alpine";

    // Built in InitializeAsync, not in a field initializer: building the container already looks for a Docker endpoint and throws
    // where there is none, which would fail the assembly fixture and with it every test, including those that need no database.
    private PostgreSqlContainer? _container;

    /// <summary>The connection string of the container's default database.</summary>
    public string ConnectionString => _startFailure is null
        ? _container!.GetConnectionString()
        : throw new InvalidOperationException("The PostgreSQL container did not start, so this integration test cannot run. Start Docker, or run without these tests using --filter-not-trait \"Category=Integration\".", _startFailure);

    private Exception? _startFailure;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        // A failed start must not fail the whole assembly: the tests that need no container still run where Docker cannot run Linux
        // containers, such as the Windows CI runner. Tests that do need it fail with the cause.
        try
        {
            _container = new PostgreSqlBuilder(Image).Build();
            await _container.StartAsync();
        }
        catch (Exception e)
        {
            _startFailure = e;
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

    /// <summary>Creates a data source. Dispose it when the test ends.</summary>
    /// <returns>The data source.</returns>
    public NpgsqlDataSource CreateDataSource() => NpgsqlDataSource.Create(ConnectionString);

    /// <summary>A schema name no other test uses, so tests share the container without sharing state.</summary>
    /// <returns>A fresh schema name.</returns>
    public static string NewSchema() => "t_" + Guid.NewGuid().ToString("N")[..16];
}
