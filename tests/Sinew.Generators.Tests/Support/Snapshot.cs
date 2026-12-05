using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Sinew.Generators.Tests.Support;

/// <summary>
/// Compares emitted code with a checked-in <c>.verified.txt</c> file. Set <c>SINEW_UPDATE_SNAPSHOTS=1</c> to
/// rewrite the files after an intended change, then review the diff.
/// </summary>
internal static class Snapshot
{
    public static void Verify(string name, string actual, [CallerFilePath] string callerFile = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(callerFile)!, "Snapshots", name + ".verified.txt");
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

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n";
}
