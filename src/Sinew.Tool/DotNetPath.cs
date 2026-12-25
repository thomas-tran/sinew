using System;
using System.IO;

namespace Sinew.Tool;

/// <summary>
/// Finds <c>dotnet</c> by full path. Windows looks in the current folder before the path when a program is started by its bare name,
/// so a repository could otherwise supply its own.
/// </summary>
internal static class DotNetPath
{
    private static readonly string FileName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>The full path of <c>dotnet</c>, or null when none is installed where the environment points.</summary>
    public static string? Find(Func<string, string?> variable, Func<string, bool> exists)
    {
        if (variable("DOTNET_HOST_PATH") is { } host && Path.IsPathFullyQualified(host) && exists(host))
        {
            return host;
        }

        foreach (var folder in $"{variable("DOTNET_ROOT")}{Path.PathSeparator}{variable("PATH")}".Split(Path.PathSeparator))
        {
            var directory = folder.Trim().Trim('"');
            var candidate = Path.Combine(directory, FileName);
            if (Path.IsPathFullyQualified(directory) && exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
