using System;
using System.IO;

namespace Sinew.Generators.Tests.Support;

/// <summary>
/// Compares emitted code with a checked-in <c>.verified.txt</c> file. Set <c>SINEW_UPDATE_SNAPSHOTS=1</c> to
/// rewrite the files after an intended change, then review the diff.
/// </summary>
internal static class Snapshot
{
    public static void Verify(string name, string actual)
    {
        var path = Path.Combine(SnapshotDirectory, name + ".verified.txt");
        var normalized = Normalize(actual);

        if (Environment.GetEnvironmentVariable("SINEW_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, normalized);
            return;
        }

        Assert.True(File.Exists(path), $"No snapshot at {path}. Run with SINEW_UPDATE_SNAPSHOTS=1 to create it.");
        Assert.Equal(Normalize(File.ReadAllText(path)), normalized);
    }

    // Found from where the tests run, not from [CallerFilePath]: CI builds are deterministic, which rewrites compile-time
    // source paths to "/_/...", so a path recorded at compile time does not exist there.
    private static string SnapshotDirectory
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Sinew.Generators.Tests.csproj")))
                {
                    return Path.Combine(dir.FullName, "Snapshots");
                }
            }

            throw new DirectoryNotFoundException($"Sinew.Generators.Tests.csproj was not found above {AppContext.BaseDirectory}.");
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n";
}
