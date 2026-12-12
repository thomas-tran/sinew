using System;
using System.Collections.Generic;
using System.Linq;

namespace Sinew.Tool;

/// <summary>The positional arguments, the options that take a value and the flags of one command line.</summary>
internal sealed record CliArguments(IReadOnlyList<string> Positional, IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> Flags)
{
    public string? Value(string name) => Values.TryGetValue(name, out var value) ? value : null;

    public bool Flag(string name) => Flags.Contains(name);

    /// <summary>Splits <paramref name="args"/>. An option that is not in either list is an error, so a misspelled option is never ignored.</summary>
    /// <param name="args">The arguments after the command name.</param>
    /// <param name="valueOptions">Options that take the next argument as their value.</param>
    /// <param name="flagOptions">Options that stand alone.</param>
    /// <param name="usage">Appended to the error for an unknown option.</param>
    public static CliArguments Parse(string[] args, IReadOnlyCollection<string> valueOptions, IReadOnlyCollection<string> flagOptions, string usage)
    {
        var positional = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
            }
            else if (flagOptions.Contains(arg))
            {
                flags.Add(arg);
            }
            else if (!valueOptions.Contains(arg))
            {
                throw new ToolException($"Unknown option '{OptionName(arg)}'.{Environment.NewLine}{usage}");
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

        return new CliArguments(positional, values, flags);
    }

    // An option written as --name=value may carry a secret; only the name is echoed.
    private static string OptionName(string arg) => arg.Split('=', 2)[0];
}
