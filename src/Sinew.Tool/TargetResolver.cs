using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Sinew.Tool;

internal readonly record struct HostResult(int ExitCode, string Output);

/// <summary>Runs <c>dotnet</c>. A seam so tests do not start a build.</summary>
internal interface IDotNetHost
{
    HostResult Run(IReadOnlyList<string> arguments);
}

/// <summary>Turns what the user typed (a .dll, a project, or a folder with one project) into the path of a built assembly.</summary>
internal sealed class TargetResolver
{
    private readonly IDotNetHost _host;
    private readonly TextWriter? _notice;

    /// <param name="host">Runs <c>dotnet</c>.</param>
    /// <param name="notice">Receives the notice printed before a project is built. Standard error in the tool, so the manifest on standard output stays clean.</param>
    public TargetResolver(IDotNetHost host, TextWriter? notice = null)
    {
        _host = host;
        _notice = notice;
    }

    /// <summary>Whether the target is a project file or a folder, which is built, and not a built assembly.</summary>
    public static bool IsProject(string target) => target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || Directory.Exists(target);

    public string ResolveAssembly(string target, string configuration, string? framework)
    {
        if (File.Exists(target))
        {
            return IsProject(target) ? BuildAndLocate(target, configuration, framework) : target;
        }

        if (Directory.Exists(target))
        {
            return BuildAndLocate(FindProject(target), configuration, framework);
        }

        throw new ToolException($"Target not found: {target}. Pass an assembly (.dll), a project (.csproj) or a folder that holds one project.");
    }

    private static string FindProject(string directory)
    {
        var projects = Directory.GetFiles(directory, "*.csproj");
        return projects.Length switch
        {
            1 => projects[0],
            0 => throw new ToolException($"No .csproj in {directory}. Pass the project or the built assembly."),
            _ => throw new ToolException($"More than one project in {directory}: {string.Join(", ", projects.Select(Path.GetFileName))}. Pass the one to read."),
        };
    }

    private string BuildAndLocate(string project, string configuration, string? framework)
    {
        // A build runs the project's MSBuild targets and analyzers, which is code from the project (threat model F9). Reading a built
        // assembly does not load it, so the notice names that safer route.
        _notice?.WriteLine($"building {project}: this runs the project's build code. Pass a built assembly (.dll) instead for a project you do not trust.");
        var build = new List<string> { "build", project, "--configuration", configuration };
        var locate = new List<string> { "msbuild", project, "-getProperty:TargetPath", $"-p:Configuration={configuration}" };
        if (framework is not null)
        {
            build.AddRange(["--framework", framework]);
            locate.Add($"-p:TargetFramework={framework}");
        }

        build.AddRange(["--nologo", "--verbosity", "quiet"]);
        locate.Add("-nologo");

        Require(_host.Run(build), "Build failed");
        var output = Require(_host.Run(locate), "Could not read the output path");
        return ReadTargetPath(output);
    }

    private static string Require(HostResult result, string what) =>
        result.ExitCode == 0 ? result.Output : throw new ToolException($"{what} (dotnet exit code {result.ExitCode}):{Environment.NewLine}{result.Output.Trim()}");

    // With one property, msbuild prints the bare value (JSON appears only for several), so the last non-empty line is the path.
    private static string ReadTargetPath(string output)
    {
        var path = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return string.IsNullOrEmpty(path)
            ? throw new ToolException("The project did not report an output assembly. A project that targets several frameworks needs --framework <tfm>.")
            : path;
    }
}
