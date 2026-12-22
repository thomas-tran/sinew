using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Sinew.Tool;

/// <summary>A shared runtime a target needs.</summary>
internal sealed record RequiredRuntime(string Name, DotNetVersion Version);

/// <summary>What <c>*.runtimeconfig.json</c> says. No <see cref="Runtimes"/> means the target is self-contained.</summary>
internal sealed record RuntimeConfig(IReadOnlyList<RequiredRuntime> Runtimes, string? RollForward);

/// <summary>Reads the files a build writes next to an assembly. A file that is not there gives <see langword="null"/>; one that is malformed is an error.</summary>
internal static class TargetFiles
{
    public static RuntimeConfig? ReadRuntimeConfig(string path) => Read(path, root =>
    {
        var options = root.GetProperty("runtimeOptions");
        var single = options.TryGetProperty("framework", out var framework) ? [framework] : Array.Empty<JsonElement>();
        var several = options.TryGetProperty("frameworks", out var frameworks) ? frameworks.EnumerateArray() : Enumerable.Empty<JsonElement>();
        return new RuntimeConfig(
            [.. single.Concat(several).Select(ReadRuntime)],
            options.TryGetProperty("rollForward", out var rollForward) ? rollForward.GetString() : null);
    });

    /// <summary>The packages and projects in <c>*.deps.json</c>, by name and version.</summary>
    public static IReadOnlyList<(string Id, string Version)>? ReadLibraries(string path) => Read(path, root => root
        .GetProperty("libraries")
        .EnumerateObject()
        .Select(library => library.Name.Split('/', 2) is [var id, var version] ? (id, version) : throw new FormatException($"'{library.Name}' is not a name and a version."))
        .ToArray());

    private static RequiredRuntime ReadRuntime(JsonElement framework)
    {
        var version = framework.GetProperty("version").GetString();
        return new RequiredRuntime(
            framework.GetProperty("name").GetString() ?? throw new FormatException("A framework has no name."),
            DotNetVersion.TryParse(version) ?? throw new FormatException($"'{version}' is not a version."));
    }

    private static T? Read<T>(string path, Func<JsonElement, T> read)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return read(JsonElement.Parse(File.ReadAllText(path)));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ToolException($"Cannot read '{path}': {ex.Message}");
        }
    }
}
