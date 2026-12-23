using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Sinew.Tool;

/// <summary>
/// <c>sinew environment check</c>: whether this machine has the SDK to build with Sinew, and whether a built target finds its runtimes
/// here and has one version of the Sinew packages. It checks only what <c>dotnet</c> and the files of a build state. It changes nothing.
/// </summary>
internal sealed class EnvironmentCommands
{
    private static readonly DotNetVersion MinimumSdk = new(10, 0, 100, string.Empty);
    private static readonly string[] ValueOptions = ["--configuration", "--framework"];

    internal const string CommandSummary = """
          sinew environment check [<target>...] [--configuration <config>] [--framework <tfm>]
        """;

    private const string Usage = $"""
        Usage:
        {CommandSummary}
        """;

    private readonly IDotNetHost _host;
    private readonly TargetResolver _resolver;
    private readonly Func<string, string?> _environment;

    /// <param name="host">Runs <c>dotnet</c>.</param>
    /// <param name="resolver">Builds a project target.</param>
    /// <param name="environment">Reads an environment variable.</param>
    public EnvironmentCommands(IDotNetHost host, TargetResolver resolver, Func<string, string?> environment)
    {
        _host = host;
        _resolver = resolver;
        _environment = environment;
    }

    private enum Status
    {
        Ok,
        Fail,
        Skip,
    }

    private sealed record Finding(Status Status, string Text);

    public int Run(string[] args, TextWriter output)
    {
        if (args is not ["check", .. var rest])
        {
            throw new ToolException(Usage);
        }

        var arguments = CliArguments.Parse(rest, ValueOptions, [], Usage);
        var targets = arguments.Positional;
        List<Finding> findings = [];

        // An assembly runs without an SDK, and a machine that only runs one has none.
        if (targets.Count == 0 || targets.Any(TargetResolver.IsProject))
        {
            findings.Add(CheckSdk());
        }

        var sdkFailed = findings.Any(finding => finding.Status == Status.Fail);
        foreach (var target in targets)
        {
            findings.AddRange(sdkFailed && TargetResolver.IsProject(target)
                ? [new Finding(Status.Skip, $"{target}: not built, because the SDK check failed")]
                : CheckTarget(_resolver.ResolveAssembly(target, arguments.Value("--configuration") ?? "Release", arguments.Value("--framework"))));
        }

        foreach (var finding in findings)
        {
            output.WriteLine(Display.Safe($"{finding.Status.ToString().ToLowerInvariant(),-4}  {finding.Text}"));
        }

        return findings.Any(finding => finding.Status == Status.Fail) ? 1 : 0;
    }

    private Finding CheckSdk()
    {
        // global.json of the current folder decides the answer, as it does for a build started here.
        var result = _host.Run(["--version"]);
        if (result.ExitCode != 0)
        {
            return new Finding(Status.Fail, $".NET SDK: 'dotnet --version' failed: {OneLine(result.Output)}");
        }

        var text = result.Output.Trim();
        var installed = DotNetVersion.TryParse(text) ?? throw new ToolException($"'dotnet --version' did not print a version: {OneLine(text)}");
        return new Finding(installed.CompareTo(MinimumSdk) >= 0 ? Status.Ok : Status.Fail, $".NET SDK {installed}; Sinew needs {MinimumSdk} or later");
    }

    private IReadOnlyList<Finding> CheckTarget(string assembly)
    {
        var name = Path.GetFileNameWithoutExtension(assembly);
        var configPath = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        var dependenciesPath = Path.ChangeExtension(assembly, ".deps.json");
        var config = TargetFiles.ReadRuntimeConfig(configPath);
        var libraries = TargetFiles.ReadLibraries(dependenciesPath);
        if (config is null && libraries is null)
        {
            throw new ToolException($"Nothing to check for '{assembly}': the build output has neither {Path.GetFileName(configPath)} nor {Path.GetFileName(dependenciesPath)} next to it.");
        }

        return
        [
            .. config is null
                ? [new Finding(Status.Skip, $"{name}: no {Path.GetFileName(configPath)}, so it is a library and names no runtime")]
                : CheckRuntimes(name, config),
            libraries is null
                ? new Finding(Status.Skip, $"{name}: no {Path.GetFileName(dependenciesPath)}, so the package versions are not known")
                : CheckPackages(name, libraries),
        ];
    }

    private IEnumerable<Finding> CheckRuntimes(string name, RuntimeConfig config)
    {
        if (config.Runtimes.Count == 0)
        {
            return [new Finding(Status.Skip, $"{name}: self-contained, so it brings its own runtime")];
        }

        var result = _host.Run(["--list-runtimes"]);
        if (result.ExitCode != 0)
        {
            throw new ToolException($"'dotnet --list-runtimes' failed: {OneLine(result.Output)}");
        }

        var installed = result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 3))
            .Where(parts => parts.Length >= 2)
            .ToLookup(parts => parts[0], parts => DotNetVersion.TryParse(parts[1]), StringComparer.OrdinalIgnoreCase);
        var rollForward = _environment("DOTNET_ROLL_FORWARD") is { Length: > 0 } overriding ? overriding : config.RollForward ?? "Minor";
        return config.Runtimes.Select(required => CheckRuntime(name, required, rollForward, [.. installed[required.Name].OfType<DotNetVersion>().Order()]));
    }

    private static Finding CheckRuntime(string name, RequiredRuntime required, string rollForward, DotNetVersion[] installed)
    {
        var accepted = installed.Where(version => Accepts(rollForward, required.Version, version)).ToList();
        var runtime = $"{name}: runtime {required.Name} {required.Version}";
        return accepted.Count > 0
            ? new Finding(Status.Ok, $"{runtime} is satisfied by {string.Join(", ", accepted)}")
            : new Finding(Status.Fail, $"{runtime} (roll forward: {rollForward}) is not installed; found {(installed.Length == 0 ? "none" : string.Join<DotNetVersion>(", ", installed))}");
    }

    // The rules of the .NET host: https://learn.microsoft.com/dotnet/core/versions/selection
    private static bool Accepts(string rollForward, DotNetVersion required, DotNetVersion installed) => rollForward.ToUpperInvariant() switch
    {
        "DISABLE" => installed == required,
        "LATESTPATCH" => installed.CompareTo(required) >= 0 && (installed.Major, installed.Minor) == (required.Major, required.Minor),
        "MINOR" or "LATESTMINOR" => installed.CompareTo(required) >= 0 && installed.Major == required.Major,
        "MAJOR" or "LATESTMAJOR" => installed.CompareTo(required) >= 0,
        _ => false,
    };

    private static Finding CheckPackages(string name, IReadOnlyList<(string Id, string Version)> libraries)
    {
        var packages = libraries.Where(library => SinewPackages.Ids.Contains(library.Id)).ToList();
        var versions = packages
            .GroupBy(package => package.Version, package => package.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToList();
        return versions.Count switch
        {
            0 => throw new ToolException($"{name} has no Sinew package among its dependencies. Is it the right target?"),
            1 when packages.Count == 1 => new Finding(Status.Ok, $"{name}: 1 Sinew package, version {versions[0].Key}"),
            1 => new Finding(Status.Ok, $"{name}: {packages.Count} Sinew packages, all version {versions[0].Key}"),
            _ => new Finding(
                Status.Fail,
                $"{name}: Sinew packages of different versions: {string.Join(", ", versions.Select(group => $"{group.Key} ({string.Join(", ", group.Order(StringComparer.Ordinal))})"))}. Use one version for all of them"),
        };
    }

    private static string OneLine(string text) => string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
