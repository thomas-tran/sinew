namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// Puts a value a sender chose into a log line. Only short printable ASCII is shown, so a sender cannot write a line break, a control
/// character or a long value into the log.
/// </summary>
internal static class LogText
{
    private const int MaxShownLength = 100;

    public static string Quote(string? value)
    {
        if (value is null)
        {
            return "(none)";
        }

        return value.Length <= MaxShownLength && IsPrintableAscii(value) ? "'" + value + "'" : $"(a value of {value.Length} characters that is not shown)";
    }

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
