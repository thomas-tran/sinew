using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Testing.Conformance;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Runs the receipt kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlReceiptConformance(PostgresFixture postgres) : ReceiptStoreConformanceTests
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

/// <summary>Runs the recurring schedule kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRecurringConformance(PostgresFixture postgres) : RecurringStoreConformanceTests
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

/// <summary>Runs the quarantine kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlQuarantineConformance(PostgresFixture postgres) : QuarantineStoreConformanceTests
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

/// <summary>Runs the retention and backlog kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRetentionConformance(PostgresFixture postgres) : RetentionStoreConformanceTests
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

/// <summary>Runs the outbox quarantine kit against PostgreSQL, each case in its own schema.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOutboxQuarantineConformance(PostgresFixture postgres) : OutboxQuarantineStoreConformanceTests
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
