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

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();

    /// <summary>The connection string of the container's default database.</summary>
    public string ConnectionString => _container.GetConnectionString();

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await _container.StartAsync();

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Creates a data source. Dispose it when the test ends.</summary>
    /// <returns>The data source.</returns>
    public NpgsqlDataSource CreateDataSource() => NpgsqlDataSource.Create(ConnectionString);

    /// <summary>A schema name no other test uses, so tests share the container without sharing state.</summary>
    /// <returns>A fresh schema name.</returns>
    public static string NewSchema() => "t_" + Guid.NewGuid().ToString("N")[..16];
}
