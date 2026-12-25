using System;
using Sinew.TestSupport;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>The DDL script is an embedded resource rendered by <see cref="PostgreSqlSchema.Script"/>. These tests need no database.</summary>
public sealed class PostgreSqlSchemaScriptTests
{
    private const string Golden = "postgresql-store.sql";

    [Fact]
    public void The_script_for_the_default_schema_equals_the_committed_script()
    {
        var rendered = SqlGolden.Normalize(PostgreSqlSchema.Script());

        Assert.Equal(SqlGolden.Committed(Golden, rendered), rendered);
    }

    [Theory]
    [InlineData("sinew")]
    [InlineData("My_Schema1")]
    public void The_rendered_script_has_no_unreplaced_token(string schema)
    {
        Assert.DoesNotContain("{{", PostgreSqlSchema.Script(schema), StringComparison.Ordinal);
        Assert.DoesNotContain("}}", PostgreSqlSchema.Script(schema), StringComparison.Ordinal);
    }

    [Fact]
    public void The_schema_name_is_quoted_in_identifiers_and_raw_in_string_literals()
    {
        var script = PostgreSqlSchema.Script("my_s1");

        Assert.Contains("CREATE SCHEMA IF NOT EXISTS \"my_s1\";", script, StringComparison.Ordinal);
        Assert.Contains("table_schema = 'my_s1'", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sinew; DROP TABLE x")]
    [InlineData("{{schema}}")]
    [InlineData("a\"b")]
    [InlineData("1abc")]
    [InlineData("sinew\n")]
    [InlineData("")]
    public void A_schema_name_that_is_not_a_plain_identifier_is_refused_before_any_text_is_built(string schema)
    {
        Assert.Throws<ArgumentException>(() => PostgreSqlSchema.Script(schema));
    }

    [Fact]
    public void The_script_resource_is_in_the_assembly_under_its_explicit_name()
    {
        Assert.Contains("Sinew.Store.PostgreSql.schema.sql", typeof(PostgreSqlSchema).Assembly.GetManifestResourceNames());
    }
}
