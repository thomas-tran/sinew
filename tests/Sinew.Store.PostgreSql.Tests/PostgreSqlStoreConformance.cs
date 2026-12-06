using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Testing.Conformance;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Runs the store conformance kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStoreConformance(PostgresFixture postgres) : StoreConformanceTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct)
    {
        _dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(_dataSource, schema, time, ct);
        return new PostgreSqlMessageStore(_dataSource, time, new PostgreSqlStoreOptions { Schema = schema });
    }

    public override async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        await base.DisposeAsync();
    }
}
