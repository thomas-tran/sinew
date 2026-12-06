namespace Sinew.Repository.Tests;

internal static class RepositoryRoot
{
    private static readonly string Root = Find();

    public static string Combine(string relative) => System.IO.Path.Combine(Root, relative);

    public static IEnumerable<string> Files(string pattern, string subdirectory = "")
    {
        var start = System.IO.Path.Combine(Root, subdirectory);
        return Directory.EnumerateFiles(start, pattern, SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f))
            .Order(StringComparer.Ordinal);
    }

    public static string Relative(string file) => System.IO.Path.GetRelativePath(Root, file).Replace((char)92, '/');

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

    private static bool IsBuildOutput(string file)
    {
        var relative = Relative(file);
        return relative.Contains("/bin/", StringComparison.Ordinal)
            || relative.Contains("/obj/", StringComparison.Ordinal)
            || relative.Contains("/node_modules/", StringComparison.Ordinal)
            || relative.StartsWith("artifacts/", StringComparison.Ordinal);
    }
}
