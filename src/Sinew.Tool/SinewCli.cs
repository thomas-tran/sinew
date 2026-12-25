using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Tool;

/// <summary>The command line: parses arguments, runs one command and returns its exit code (0 ok, 1 violations or an operation that did not succeed, 2 the tool could not run).</summary>
internal static class SinewCli
{
    private const string Usage = $"""
        Usage: sinew <command> [options]

          sinew manifest <target>... [--out <file>] [--configuration <config>] [--framework <tfm>]
              Writes the route manifest (JSON). Without --out it goes to standard output.
          sinew manifest check <target>... --baseline <file> [--fail-on <classes>] [--configuration <config>] [--framework <tfm>]
              Compares the current routes with a committed manifest. Exit code 1 when a difference is in --fail-on
              (comma separated: widening, narrowing, changed, or any; default any, so the committed manifest never goes stale).
          sinew explain <message full name> (<target>... | --manifest <file>)
              Prints the pipeline stages of one route.
        {EnvironmentCommands.CommandSummary}
              Checks that the .NET SDK can build with Sinew and, for each target, that the runtimes it needs are installed here and that its
              Sinew packages have one version. Exit code 1 when a check fails.
        {TopologyCommands.CommandSummary}
              Shows what a service sends and receives and which identity needs which right on the broker, or compares that with a committed file.
              <file> is what the service wrote with MessagingTopology.ToJson(): destinations are configured at run time, so an assembly has none.
        {QuarantineCommands.CommandSummary}
              Lists, reads, replays or discards the messages a service parked in its quarantine, through the endpoints the service maps with
              MapSinewQuarantine. --url is the address it maps, for example https://inventory.example.com/sinew/quarantine. The bearer token is
              read from the environment variable SINEW_TOKEN, or from the variable named by --token-env; it is never taken from the command
              line. Plain http is accepted only for localhost. The service replays through its own handlers and records the token's sub claim.

        <target> is a built assembly (.dll), a project (.csproj) or a folder that holds one project. A project is built first, which runs the project's own build code
        (MSBuild targets and analyzers): use a project target only for projects you trust, or pass the built assembly.
        The routes of the assemblies a target references in its output folder, such as its module projects, are read too.
        Exit codes: 0 done, 1 violations, a failed check, or a message that was not handled or not found, 2 the tool could not run.
        """;

    private static readonly string[] ValueOptions = ["--out", "--baseline", "--fail-on", "--configuration", "--framework", "--manifest"];

    // Every class: any difference means the committed file no longer matches the code, and a stale file shows a reviewer
    // unrelated changes next to the next access change.
    private static readonly ChangeClass[] DefaultFailOn = Enum.GetValues<ChangeClass>();

    /// <param name="args">The command line.</param>
    /// <param name="output">Standard output.</param>
    /// <param name="error">Standard error.</param>
    /// <param name="host">Runs <c>dotnet</c>, to build a project target or to ask for the installed versions.</param>
    /// <param name="http">Sends the quarantine commands' requests, or <see langword="null"/> for a real client. A seam for tests.</param>
    /// <param name="environment">Reads an environment variable, or <see langword="null"/> for the process environment. A seam for tests.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, IDotNetHost host, HttpMessageHandler? http = null, Func<string, string?>? environment = null)
    {
        try
        {
            var variables = environment ?? Environment.GetEnvironmentVariable;
            var resolver = new TargetResolver(host, error);
            return await DispatchAsync(args, output, error, resolver, new EnvironmentCommands(host, resolver, variables), new QuarantineCommands(http, variables)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ToolException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine($"error: {Display.SafeLines(ex.Message)}");
            return 2;
        }
    }

    private static async Task<int> DispatchAsync(string[] args, TextWriter output, TextWriter error, TargetResolver resolver, EnvironmentCommands environment, QuarantineCommands quarantine)
    {
        if (args.Length == 0)
        {
            error.WriteLine(Usage);
            return 2;
        }

        switch (args[0])
        {
            case "--help" or "-h" or "help":
                output.WriteLine(Usage);
                return 0;
            case "manifest" when args.Length > 1 && args[1] == "check":
                return Check(Parse(args[2..]), output, error, resolver);
            case "manifest":
                return WriteManifest(Parse(args[1..]), output, error, resolver);
            case "explain":
                return Explain(Parse(args[1..]), output, resolver);
            case "environment":
                return environment.Run(args[1..], output);
            case "topology":
                return TopologyCommands.Run(args[1..], output);
            case "quarantine":
                return await quarantine.RunAsync(args[1..], output, error).ConfigureAwait(false);
            default:
                throw new ToolException($"Unknown command '{args[0]}'.{Environment.NewLine}{Usage}");
        }
    }

    private static int WriteManifest(CliArguments arguments, TextWriter output, TextWriter error, TargetResolver resolver)
    {
        if (arguments.Positional.Count == 0)
        {
            throw new ToolException("Usage: sinew manifest <target>... [--out <file>]. Give an assembly, a project or a folder.");
        }

        var manifest = Load(arguments, resolver, error);
        var json = manifest.ToJson();
        if (arguments.Value("--out") is { } path)
        {
            File.WriteAllText(path, json);
            error.WriteLine($"Wrote {manifest.Routes.Count} routes to {path}");
        }
        else
        {
            output.Write(json);
        }

        return 0;
    }

    private static int Check(CliArguments arguments, TextWriter output, TextWriter error, TargetResolver resolver)
    {
        var baselinePath = arguments.Value("--baseline");
        if (arguments.Positional.Count == 0 || baselinePath is null)
        {
            throw new ToolException("Usage: sinew manifest check <target>... --baseline <file> [--fail-on <classes>]. Both a target and --baseline are required.");
        }

        var failOn = ParseFailOn(arguments.Value("--fail-on"));
        var baseline = ReadManifestFile(baselinePath, "baseline");
        var current = Load(arguments, resolver, error).Routes;

        var changes = ManifestDiff.Compare(baseline, current);
        if (changes.Count == 0)
        {
            output.WriteLine($"The manifest matches the baseline ({current.Count} routes).");
            return 0;
        }

        var violations = changes.Count(change => failOn.Contains(change.Class));
        WriteReport(output, changes, baseline.Count, current.Count, violations, baselinePath, arguments.Positional);
        return violations > 0 ? 1 : 0;
    }

    private static void WriteReport(TextWriter output, IReadOnlyList<ManifestChange> changes, int baselineCount, int currentCount, int violations, string baselinePath, IReadOnlyList<string> targets)
    {
        output.WriteLine($"Manifest check: {baselineCount} routes in the baseline, {currentCount} now.");
        foreach (var group in Enum.GetValues<ChangeClass>())
        {
            var inGroup = changes.Where(change => change.Class == group).ToList();
            if (inGroup.Count == 0)
            {
                continue;
            }

            output.WriteLine();
            output.WriteLine($"{group.ToString().ToUpperInvariant()} ({inGroup.Count}){GroupHint(group)}");
            foreach (var route in inGroup.GroupBy(change => change.RouteId))
            {
                output.WriteLine($"  {Display.Safe(route.Key)}");
                foreach (var change in route)
                {
                    output.WriteLine($"    {change.Rule} {Display.Safe(change.Description)}");
                }
            }
        }

        output.WriteLine();
        if (violations == 0)
        {
            output.WriteLine("No violations: every difference is outside --fail-on.");
            return;
        }

        output.WriteLine($"Violations: {violations}. If the change is intended, have it reviewed, then update the baseline:");
        output.WriteLine($"  sinew manifest {string.Join(' ', targets)} --out {baselinePath}");
    }

    private static string GroupHint(ChangeClass group) => group switch
    {
        ChangeClass.Widening => " - more callers or weaker checks, needs a security review",
        ChangeClass.Narrowing => " - fewer callers or stronger checks, the baseline is stale",
        _ => " - does not change who can call a route",
    };

    private static int Explain(CliArguments arguments, TextWriter output, TargetResolver resolver)
    {
        const string explainUsage = "Usage: sinew explain <message full name> (<target>... | --manifest <file>)";
        if (arguments.Positional.Count == 0)
        {
            throw new ToolException(explainUsage);
        }

        var message = arguments.Positional[0];
        IReadOnlyList<RouteDescriptor> routes;
        if (arguments.Value("--manifest") is { } manifestPath)
        {
            routes = ReadManifestFile(manifestPath, "manifest");
        }
        else if (arguments.Positional.Count > 1)
        {
            routes = Load(arguments with { Positional = [.. arguments.Positional.Skip(1)] }, resolver).Routes;
        }
        else
        {
            throw new ToolException($"{explainUsage}. Give an assembly or a manifest to read.");
        }

        var route = routes.FirstOrDefault(r => r.Id == message) ?? throw new ToolException(NoRoute(message, routes));
        output.Write(ExplainText(route));
        return 0;
    }

    private static string NoRoute(string message, IReadOnlyList<RouteDescriptor> routes)
    {
        var near = routes.Select(r => r.Id).Where(id => id.Contains(message, StringComparison.OrdinalIgnoreCase)).Take(5).ToList();
        return near.Count > 0
            ? $"No route '{message}'. Routes that contain that text: {string.Join(", ", near)}."
            : $"No route '{message}'. Use the full name of the message type, for example Shop.Orders.PlaceOrder; 'sinew manifest' lists every route.";
    }

    private static string ExplainText(RouteDescriptor route)
    {
        var text = new StringBuilder();
        text.Append($"{Display.Safe(route.Id)} ({route.Kind.ToString().ToLowerInvariant()})\n");
        text.Append(route.Access == AccessLevel.Protected
            ? $"  Access: protected{(route.Policy is null ? string.Empty : $", policy \"{Display.Safe(route.Policy)}\"")}, callers: {Display.Callers(route.Callers)}\n"
            : "  Access: internal (in-process callers only)\n");
        if (route.Pipeline.Count == 0)
        {
            text.Append("  Pipeline: not recorded for this route.\n");
            return text.ToString();
        }

        text.Append("  Pipeline, in execution order:\n");
        for (var i = 0; i < route.Pipeline.Count; i++)
        {
            var (label, meaning) = StageDescriptions.Describe(route.Pipeline[i], route);
            text.Append($"    {i + 1}. {Display.Safe(label)}{(meaning.Length == 0 ? string.Empty : $" - {Display.Safe(meaning)}")}\n");
        }

        return text.ToString();
    }

    // The assemblies the routes came from go to `sources`, so a reader can confirm every module project was found.
    private static RouteManifest Load(CliArguments arguments, TargetResolver resolver, TextWriter? sources = null)
    {
        var configuration = arguments.Value("--configuration") ?? "Release";
        var framework = arguments.Value("--framework");
        var assemblies = arguments.Positional.Select(target => resolver.ResolveAssembly(target, configuration, framework)).ToList();
        var routesByAssembly = AssemblyRouteReader.ReadByAssembly(assemblies);
        sources?.WriteLine("Routes read from " + string.Join(", ", routesByAssembly
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{Display.Safe(entry.Key)} ({entry.Value.Count})")) + ".");
        return RouteManifest.Create(routesByAssembly.Values.SelectMany(routes => routes));
    }

    private static IReadOnlyList<RouteDescriptor> ReadManifestFile(string path, string what)
    {
        if (!File.Exists(path))
        {
            throw new ToolException($"The {what} file was not found: {path}. Create it with 'sinew manifest <target> --out {path}'.");
        }

        try
        {
            return RouteManifestJson.Read(File.ReadAllText(path));
        }
        catch (FormatException ex)
        {
            throw new ToolException($"The {what} '{path}' is not a valid manifest: {ex.Message}");
        }
    }

    private static HashSet<ChangeClass> ParseFailOn(string? value)
    {
        if (value is null)
        {
            return [.. DefaultFailOn];
        }

        var result = new HashSet<ChangeClass>();
        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Equals("any", StringComparison.OrdinalIgnoreCase))
            {
                result.UnionWith(Enum.GetValues<ChangeClass>());
            }
            else if (Enum.TryParse<ChangeClass>(token, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            {
                result.Add(parsed);
            }
            else
            {
                throw new ToolException($"Unknown class '{token}' in --fail-on. Use widening, narrowing, changed or any, separated by commas.");
            }
        }

        return result.Count > 0
            ? result
            : throw new ToolException("--fail-on names no class. Use widening, narrowing, changed or any, separated by commas; leave the option out to fail on every class.");
    }

    private static CliArguments Parse(string[] args) => CliArguments.Parse(args, ValueOptions, [], Usage);
}
