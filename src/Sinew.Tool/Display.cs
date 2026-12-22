using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Sinew.Tool;

/// <summary>Text for people, written the same way in every command so reports read alike.</summary>
internal static class Display
{
    /// <summary>Caller kinds by name in ordinal order, the order the manifest writes them.</summary>
    public static string Callers(CallerKinds kinds) => string.Join(
        ", ",
        Enum.GetValues<CallerKinds>()
            .Where(kind => kind is not (CallerKinds.None or CallerKinds.All) && kinds.HasFlag(kind))
            .Select(kind => kind.ToString())
            .Order(StringComparer.Ordinal));

    /// <summary>Replaces control characters with <c>?</c>, so text from a server cannot move the cursor, recolour the terminal or fake a line.</summary>
    public static string Safe(string? text) =>
        text is null ? string.Empty : string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.IsControl(source[i]) ? '?' : source[i];
            }
        });

    /// <summary>Writes a header and rows in columns as wide as their longest cell. Every cell goes through <see cref="Safe"/>.</summary>
    public static void WriteTable(TextWriter output, string[] header, IEnumerable<string[]> rows)
    {
        var lines = rows.Select(row => row.Select(Safe).ToArray()).Prepend(header).ToList();
        var widths = Enumerable.Range(0, header.Length).Select(column => lines.Max(line => line[column].Length)).ToArray();
        foreach (var line in lines)
        {
            output.WriteLine(string.Join("  ", line.Select((cell, column) => cell.PadRight(widths[column]))).TrimEnd());
        }
    }

    /// <summary>Removes <c>user:password@</c> from an address as typed, so a credential in <c>--url</c> never reaches the terminal or a CI log.</summary>
    public static string WithoutUserInfo(string address)
    {
        var authority = address.IndexOf("://", StringComparison.Ordinal);
        if (authority < 0)
        {
            return address;
        }

        var start = authority + 3;
        var end = address.AsSpan(start).IndexOfAny('/', '?', '#');
        var authorityEnd = end < 0 ? address.Length : start + end;
        var at = address.LastIndexOf('@', authorityEnd - 1, authorityEnd - start);
        return at < 0 ? address : address.Remove(start, at - start + 1);
    }
}
