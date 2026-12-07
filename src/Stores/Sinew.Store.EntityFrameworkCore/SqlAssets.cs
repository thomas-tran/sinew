using System;
using System.IO;
using System.Reflection;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// Loads the DDL scripts embedded in this assembly and fills in the schema name (ADR M15). A script is read from the assembly that
/// runs it, never from a file beside it. The schema name is validated here, before it is substituted.
/// </summary>
internal static class SqlAssets
{
    // The explicit LogicalName values in the project file, so a folder or namespace rename never renames a resource.
    public const string PostgreSqlScript = "Sinew.Store.EntityFrameworkCore.postgresql.schema.sql";
    public const string SqlServerScript = "Sinew.Store.EntityFrameworkCore.sqlserver.schema.sql";

    /// <summary>
    /// Renders a script. <c>{{schema}}</c> is the raw name, for string literals; <c>{{qschema}}</c> is the quoted name, for identifiers;
    /// <c>{{bin}}</c> is the binary collation clause (T-SQL only).
    /// </summary>
    public static string Render(string resource, string schema, string quotedSchema, string? binaryCollation = null)
    {
        StoreDialect.ValidateSchema(schema);
        var text = Load(resource)
            .Replace("{{qschema}}", quotedSchema, StringComparison.Ordinal)
            .Replace("{{schema}}", schema, StringComparison.Ordinal);
        if (binaryCollation is not null)
        {
            text = text.Replace("{{bin}}", binaryCollation, StringComparison.Ordinal);
        }

        if (text.Contains("{{", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The embedded script '{resource}' has a token that is not replaced. This is a defect in the package.");
        }

        return text;
    }

    private static string Load(string resource)
    {
        var stream = typeof(SqlAssets).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The embedded script '{resource}' is missing from {typeof(SqlAssets).Assembly.GetName().Name}. This is a defect in the package.");
        using (stream)
        using (var reader = new StreamReader(stream))
        {
            // A checkout with CRLF must not change the text that runs.
            return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        }
    }
}
