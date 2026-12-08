using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Sinew.Infrastructure;

namespace Sinew.Tool;

/// <summary>The command line: parses arguments, runs one command and returns its exit code (0 ok, 1 violations, 2 the tool could not run).</summary>
internal static class SinewCli
{
    private const string Usage = """
        Usage: sinew <command> [options]

          sinew manifest <target>... [--out <file>] [--configuration <config>] [--framework <tfm>]
              Writes the route manifest (JSON). Without --out it goes to standard output.
          sinew manifest check <target>... --baseline <file> [--fail-on <classes>] [--configuration <config>] [--framework <tfm>]
              Compares the current routes with a committed manifest. Exit code 1 when a difference is in --fail-on
              (comma separated: widening, narrowing, changed, or any; default widening,narrowing).
          sinew explain <message full name> (<target>... | --manifest <file>)
              Prints the pipeline stages of one route.

        <target> is a built assembly (.dll), a project (.csproj) or a folder that holds one project. A project is built first, which runs the project's own build code
        (MSBuild targets and analyzers): use a project target only for projects you trust, or pass the built assembly.
        Exit codes: 0 no violations, 1 violations, 2 the tool could not run.
        """;

    private static readonly string[] ValueOptions = ["--out", "--baseline", "--fail-on", "--configuration", "--framework", "--manifest"];

    private static readonly ChangeClass[] DefaultFailOn = [ChangeClass.Widening, ChangeClass.Narrowing];

    public static int Run(string[] args, TextWriter output, TextWriter error, IDotNetHost host)
    {
        try
        {
            return Dispatch(args, output, error, new TargetResolver(host, error));
        }
        catch (Exception ex) when (ex is ToolException or FormatException or InvalidOperationException)
        {
            error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static int Dispatch(string[] args, TextWriter output, TextWriter error, TargetResolver resolver)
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
                return Check(Parse(args[2..]), output, resolver);
            case "manifest":
                return WriteManifest(Parse(args[1..]), output, error, resolver);
            case "explain":
                return Explain(Parse(args[1..]), output, resolver);
            default:
                throw new ToolException($"Unknown command '{args[0]}'.{Environment.NewLine}{Usage}");
        }
    }

    private static int WriteManifest(Arguments arguments, TextWriter output, TextWriter error, TargetResolver resolver)
    {
        if (arguments.Positional.Count == 0)
        {
            throw new ToolException("Usage: sinew manifest <target>... [--out <file>]. Give an assembly, a project or a folder.");
        }

        var manifest = Load(arguments, resolver);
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

    private static int Check(Arguments arguments, TextWriter output, TargetResolver resolver)
    {
        var baselinePath = arguments.Value("--baseline");
        if (arguments.Positional.Count == 0 || baselinePath is null)
        {
            throw new ToolException("Usage: sinew manifest check <target>... --baseline <file> [--fail-on <classes>]. Both a target and --baseline are required.");
        }

        var failOn = ParseFailOn(arguments.Value("--fail-on"));
        var baseline = ReadManifestFile(baselinePath, "baseline");
        var current = Load(arguments, resolver).Routes;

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
                output.WriteLine($"  {route.Key}");
                foreach (var change in route)
                {
                    output.WriteLine($"    {change.Rule} {change.Description}");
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

    private static int Explain(Arguments arguments, TextWriter output, TargetResolver resolver)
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
        text.Append($"{route.Id} ({route.Kind.ToString().ToLowerInvariant()})\n");
        text.Append(route.Access == AccessLevel.Protected
            ? $"  Access: protected{(route.Policy is null ? string.Empty : $", policy \"{route.Policy}\"")}, callers: {Display.Callers(route.Callers)}\n"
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
            text.Append($"    {i + 1}. {label}{(meaning.Length == 0 ? string.Empty : $" - {meaning}")}\n");
        }

        return text.ToString();
    }

    private static RouteManifest Load(Arguments arguments, TargetResolver resolver)
    {
        var configuration = arguments.Value("--configuration") ?? "Release";
        var framework = arguments.Value("--framework");
        var routes = arguments.Positional
            .SelectMany(target => AssemblyRouteReader.Read(resolver.ResolveAssembly(target, configuration, framework)))
            .ToList();
        return RouteManifest.Create(routes);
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

        return result;
    }

    private static Arguments Parse(string[] args)
    {
        var positional = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
            }
            else if (!ValueOptions.Contains(arg))
            {
                throw new ToolException($"Unknown option '{arg}'.{Environment.NewLine}{Usage}");
            }
            else if (i + 1 >= args.Length)
            {
                throw new ToolException($"Option '{arg}' needs a value.");
            }
            else
            {
                values[arg] = args[++i];
            }
        }

        return new Arguments(positional, values);
    }

    private sealed record Arguments(IReadOnlyList<string> Positional, IReadOnlyDictionary<string, string> Values)
    {
        public string? Value(string name) => Values.TryGetValue(name, out var value) ? value : null;
    }
}
