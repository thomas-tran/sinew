using System;
using Sinew.TestSupport;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>The DDL scripts are embedded resources rendered by the dialects. These tests need no database.</summary>
public sealed class SqlAssetTests
{
    public static TheoryData<EfCoreStoreProvider, string, string> Dialects => new()
    {
        { EfCoreStoreProvider.PostgreSql, "efcore-postgresql.sql", "Sinew.Store.EntityFrameworkCore.postgresql.schema.sql" },
        { EfCoreStoreProvider.SqlServer, "efcore-sqlserver.sql", "Sinew.Store.EntityFrameworkCore.sqlserver.schema.sql" },
    };

    [Theory]
    [MemberData(nameof(Dialects))]
    public void The_script_for_the_default_schema_equals_the_committed_script(EfCoreStoreProvider provider, string file, string resource)
    {
        _ = resource;
        var rendered = SqlGolden.Normalize(EfCoreSchema.Script(provider));

        Assert.Equal(SqlGolden.Committed(file, rendered), rendered);
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void The_rendered_script_has_no_unreplaced_token(EfCoreStoreProvider provider, string file, string resource)
    {
        _ = (file, resource);
        var script = EfCoreSchema.Script(provider, "My_Schema1");

        Assert.DoesNotContain("{{", script, StringComparison.Ordinal);
        Assert.DoesNotContain("}}", script, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void The_script_resource_is_in_the_assembly_under_its_explicit_name(EfCoreStoreProvider provider, string file, string resource)
    {
        _ = (provider, file);

        Assert.Contains(resource, typeof(EfCoreSchema).Assembly.GetManifestResourceNames());
    }

    [Fact]
    public void The_SQL_Server_script_applies_the_binary_collation_where_keys_are_compared()
    {
        var script = EfCoreSchema.Script(EfCoreStoreProvider.SqlServer);

        Assert.Contains("message_id       nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sinew; DROP TABLE x")]
    [InlineData("{{schema}}")]
    [InlineData("a-b")]
    [InlineData("")]
    public void A_dialect_refuses_a_schema_name_that_is_not_a_plain_identifier_on_its_own(string schema)
    {
        Assert.Throws<ArgumentException>(() => new PostgreSqlDialect(schema));
        Assert.Throws<ArgumentException>(() => new SqlServerDialect(schema));
    }

    [Fact]
    public void The_PostgreSQL_script_guards_the_quarantine_audit_columns_like_the_ADO_store_script()
    {
        var script = EfCoreSchema.Script(EfCoreStoreProvider.PostgreSql, "my_s1");

        Assert.Contains("table_name = 'quarantine' AND column_name = 'resolved_by'", script, StringComparison.Ordinal);
        Assert.Contains("table_name = 'quarantine' AND column_name = 'resolution_note'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_SQL_Server_script_guards_the_quarantine_audit_columns()
    {
        var script = EfCoreSchema.Script(EfCoreStoreProvider.SqlServer, "my_s1");

        Assert.Contains("COL_LENGTH(N'[my_s1].quarantine', N'resolved_by') IS NULL", script, StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH(N'[my_s1].quarantine', N'resolution_note') IS NULL", script, StringComparison.Ordinal);
    }
}
