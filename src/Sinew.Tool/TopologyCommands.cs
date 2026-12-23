using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Sinew.Messaging;

namespace Sinew.Tool;

/// <summary>
/// <c>sinew topology</c>: shows or compares the messaging topology a service wrote with <see cref="MessagingTopology.ToJson"/>. The tool
/// reads files only. It does not run the service, and it calls no broker.
/// </summary>
internal static class TopologyCommands
{
    private static readonly string[] ValueOptions = ["--baseline"];

    internal const string CommandSummary = """
          sinew topology <file>
          sinew topology check <file> --baseline <file>
        """;

    private const string Usage = $"""
        Usage:
        {CommandSummary}
        """;

    public static int Run(string[] args, TextWriter output)
    {
        var check = args.Length > 0 && args[0] == "check";
        var arguments = CliArguments.Parse(check ? args[1..] : args, check ? ValueOptions : [], [], Usage);
        if (arguments.Positional.Count != 1)
        {
            throw new ToolException($"Give one topology file.{Environment.NewLine}{Usage}");
        }

        var path = arguments.Positional[0];
        if (!check)
        {
            Show(Read(path), output);
            return 0;
        }

        var baselinePath = arguments.Value("--baseline") ?? throw new ToolException($"'topology check' needs --baseline <file>, the committed topology.{Environment.NewLine}{Usage}");
        return Check(Read(path), Read(baselinePath), output);
    }

    private static TopologyDocument Read(string path)
    {
        if (Directory.Exists(path) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException(
                $"'{path}' is not a topology file. Destinations and subscriptions are configured at run time in AddSinewMessaging, so a built assembly does not contain them, and the tool does not run your application. Have the application write MessagingTopology.ToJson() to a file and pass that file.");
        }

        if (!File.Exists(path))
        {
            throw new ToolException($"The topology file was not found: {path}. The application writes it with MessagingTopology.ToJson().");
        }

        try
        {
            return MessagingTopologyJson.Read(File.ReadAllText(path));
        }
        catch (FormatException ex)
        {
            throw new ToolException($"Cannot read '{path}': {ex.Message}");
        }
    }

    private static void Show(TopologyDocument topology, TextWriter output)
    {
        output.WriteLine($"Transport: {TransportText(topology.Transport)}");
        output.WriteLine();
        output.WriteLine($"Sends ({topology.Sends.Count})");
        Display.WriteTable(output, ["DESTINATION", "CONTRACT", "VERSION", "ORDERING KEY", "ENCRYPTED", "THROUGH"], topology.Sends
            .Select(s => new[] { s.Destination, s.Contract, Number(s.Version), YesNo(s.OrderingKey), YesNo(s.Encrypted), Path(s) }));
        output.WriteLine();
        output.WriteLine($"Subscriptions ({topology.Subscriptions.Count})");
        Display.WriteTable(output, ["CONSUMER", "SOURCE", "MODE", "ORDERED"], topology.Subscriptions
            .Select(s => new[] { s.Consumer, s.Source, s.Mode, YesNo(s.Ordered) }));
        output.WriteLine();
        output.WriteLine($"Rights ({topology.Access.Count}), without the right to create or inspect entities");
        Display.WriteTable(output, ["IDENTITY", "RIGHT", "KIND", "ENTITY"], topology.Access
            .Select(a => new[] { a.Identity, a.Right, a.Kind, a.Entity }));
    }

    private static int Check(TopologyDocument current, TopologyDocument baseline, TextWriter output)
    {
        List<string> changes =
        [
            .. Changes(baseline.Access, current.Access, a => $"right: {a.Identity} {a.Right} {a.Kind} {a.Entity}"),
            .. Changes(baseline.Sends, current.Sends, SendText),
            .. Changes(baseline.Subscriptions, current.Subscriptions, s => $"subscription: {s.Consumer} reads {s.Source}, {s.Mode}{(s.Ordered ? ", ordered" : string.Empty)}"),
            .. Changes([baseline.Transport], [current.Transport], t => $"transport: {TransportText(t)}"),
        ];
        if (changes.Count == 0)
        {
            output.WriteLine($"The topology matches the baseline (sends: {Number(current.Sends.Count)}, subscriptions: {Number(current.Subscriptions.Count)}, rights: {Number(current.Access.Count)}).");
            return 0;
        }

        output.WriteLine($"Topology check: {Number(changes.Count)} {(changes.Count == 1 ? "difference" : "differences")} (+ added, - removed).");
        foreach (var change in changes)
        {
            output.WriteLine($"  {change}");
        }

        output.WriteLine("If the change is intended, have it reviewed and change the rights on the broker, then commit the new file as the baseline.");
        return 1;
    }

    // The entries are compared, not their text: two names that print the same are still two names.
    private static IEnumerable<string> Changes<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, string> text) =>
        after.Except(before).Select(entry => (Sign: '+', Text: text(entry)))
            .Concat(before.Except(after).Select(entry => (Sign: '-', Text: text(entry))))
            .OrderBy(change => change.Text, StringComparer.Ordinal)
            .Select(change => Display.Safe($"{change.Sign} {change.Text}"));

    private static string SendText(TopologySend send) =>
        $"send: {send.Destination} {send.Contract} version {Number(send.Version)}{(send.OrderingKey ? ", ordering key" : string.Empty)}{(send.Encrypted ? ", encrypted" : string.Empty)}, through {Path(send)}";

    private static string TransportText(TopologyTransport transport) => Display.Safe($"{transport.Name} (ordering: {transport.Ordering})");

    private static string Path(TopologySend send) => send.Direct ? "direct" : "outbox";

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
