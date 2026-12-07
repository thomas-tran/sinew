using System;
using System.IO;

namespace Sinew.TestSupport;

/// <summary>
/// The rendered DDL scripts committed under <c>scripts/sql</c>. A test renders a script through the code a store runs and compares
/// it with the committed file, so a change to an embedded script that is not reviewed as a change to the file fails the build.
/// After an intended change, run the test once with <c>SINEW_UPDATE_SQL=1</c> to rewrite the file, then review the diff.
/// </summary>
internal static class SqlGolden
{
    public const string UpdateVariable = "SINEW_UPDATE_SQL";

    public static string PathOf(string file) => Path.Combine(RepositoryRoot(), "scripts", "sql", file);

    // Line endings are normalised so a checkout with CRLF compares like one with LF; .gitattributes pins *.sql to LF as well.
    public static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Returns the committed script, or rewrites it from <paramref name="rendered"/> when the update variable is set.</summary>
    public static string Committed(string file, string rendered)
    {
        var path = PathOf(file);
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(path, Normalize(rendered));
        }

        return Normalize(File.ReadAllText(path));
    }

    private static string RepositoryRoot()
    {
        // Walks up from the test binaries, not from a compile-time path, so CI path rewriting does not matter.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Sinew.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Sinew.slnx was not found above " + AppContext.BaseDirectory + ". Run the tests from a checkout of the repository.");
    }
}
