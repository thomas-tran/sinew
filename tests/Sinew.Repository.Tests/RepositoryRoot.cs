namespace Sinew.Repository.Tests;

internal static class RepositoryRoot
{
    private static readonly string Root = Find();

    public static string Combine(string relative) => System.IO.Path.Combine(Root, relative);

    public static IEnumerable<string> Files(string pattern, string subdirectory = "")
    {
        var start = System.IO.Path.Combine(Root, subdirectory);
        return Directory.EnumerateFiles(start, pattern, SearchOption.AllDirectories)
            .Where(f => IsSource(Relative(f)))
            .Order(StringComparer.Ordinal);
    }

    public static string Relative(string file) => System.IO.Path.GetRelativePath(Root, file).Replace((char)92, '/');

    /// <summary>Whether a file belongs to this checkout's source: not build output, and not another checkout kept inside this one.</summary>
    public static bool IsSource(string relative) =>
        !relative.Contains("/bin/", StringComparison.Ordinal)
        && !relative.Contains("/obj/", StringComparison.Ordinal)
        && !relative.Contains("/node_modules/", StringComparison.Ordinal)
        && !relative.StartsWith("artifacts/", StringComparison.Ordinal)
        && !relative.StartsWith(".claude/worktrees/", StringComparison.Ordinal);

    // Walks up from the test binaries, not from a compile-time path, so CI path rewriting does not matter.
    private static string Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "Sinew.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Sinew.slnx was not found above " + AppContext.BaseDirectory + ". Run the tests from a checkout of the repository.");
    }
}
