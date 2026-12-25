using System.Globalization;

namespace Sinew.Messaging;

/// <summary>
/// Puts a value read from a received message into a diagnostic. Diagnostics reach logs, quarantine records and the operator API, so a
/// sender must not be able to put a line break, a control character or a long value there: only short printable ASCII is shown.
/// </summary>
internal static class WireText
{
    private const int MaxShownLength = 100;

    public static string Quote(string value) => CanShow(value) ? "'" + value + "'" : Hidden(value);

    /// <summary>The value without quotes, for a log property that queries match on.</summary>
    public static string Show(string value) => CanShow(value) ? value : Hidden(value);

    private static bool CanShow(string value) => value.Length <= MaxShownLength && IsPrintableAscii(value);

    private static string Hidden(string value) =>
        "(a value of " + value.Length.ToString(CultureInfo.InvariantCulture) + " characters that is not shown)";

    private static bool IsPrintableAscii(string value)
    {
        foreach (var c in value)
        {
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}
