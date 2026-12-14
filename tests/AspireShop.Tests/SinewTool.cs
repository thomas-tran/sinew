using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace AspireShop.Tests;

/// <summary>Builds the sinew tool from source once per run, into its own folder, and gives the path of its assembly.</summary>
internal static class SinewTool
{
    private static readonly Lazy<Task<string>> Built = new(BuildAsync);

    public static Task<string> AssemblyPathAsync() => Built.Value;

    private static async Task<string> BuildAsync()
    {
        var output = Path.Combine(AppContext.BaseDirectory, "tool");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "build", Metadata("SinewToolProject"), "-c", Metadata("BuildConfiguration"), "-o", output, "--nologo", "-v", "q" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(CancellationToken.None);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Building the sinew tool exited {process.ExitCode}. Output: {await stdout} Error: {await stderr}");
        }

        return Path.Combine(output, "Sinew.Tool.dll");
    }

    private static string Metadata(string key) =>
        typeof(SinewTool).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;
}
