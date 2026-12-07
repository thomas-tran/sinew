using System;
using System.IO;
using System.Reflection;

namespace Sinew.Store.PostgreSql;

/// <summary>
/// Loads the DDL script embedded in this assembly and fills in the schema name (ADR M15). The script is read from the assembly that
/// runs it, never from a file beside it. The schema name must be validated by the caller before it reaches <see cref="Render"/>.
/// </summary>
internal static class SqlAssets
{
    // The explicit LogicalName in the project file, so a folder or namespace rename never renames the resource.
    public const string SchemaScript = "Sinew.Store.PostgreSql.schema.sql";

    /// <summary>Renders a script. <c>{{schema}}</c> is the raw name, for string literals; <c>{{qschema}}</c> is the quoted name, for identifiers.</summary>
    public static string Render(string resource, string schema, string quotedSchema)
    {
        var text = Load(resource)
            .Replace("{{qschema}}", quotedSchema, StringComparison.Ordinal)
            .Replace("{{schema}}", schema, StringComparison.Ordinal);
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
