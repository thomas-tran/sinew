using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Sinew.Messaging;

/// <summary>
/// The one rule for every opaque identifier the envelope carries (message, correlation and causation IDs, business key name and value).
/// Used at staging and when an envelope is read, so a value Sinew would refuse to send is also refused when received.
/// </summary>
internal static class IdRules
{
    /// <summary>Checks a value and says what is wrong with it. Control characters are refused because they break broker headers and some database drivers (PostgreSQL text cannot hold NUL).</summary>
    /// <param name="subject">What the value is, as it should read in a sentence: "message ID" or "envelope attribute 'id'".</param>
    /// <param name="value">The value.</param>
    /// <param name="error">The sentence, when the method returns <see langword="false"/>. It never contains the value, which may be hostile or secret.</param>
    /// <returns><see langword="true"/> when the value is acceptable.</returns>
    public static bool TryCheck(string subject, string value, [NotNullWhen(false)] out string? error)
    {
        if (value.Length == 0)
        {
            error = "The " + subject + " is empty.";
            return false;
        }

        if (value.Length > EnvelopeFormat.MaxIdLength)
        {
            error = "The " + subject + " is " + value.Length.ToString(CultureInfo.InvariantCulture)
                + " characters; the limit is " + EnvelopeFormat.MaxIdLength.ToString(CultureInfo.InvariantCulture)
                + ". It is never truncated: use a shorter value.";
            return false;
        }

        return TryCheckText(subject, value, out error);
    }

    /// <summary>Checks free text that has no length rule of its own (the ordering key, subject, source and type): only control characters and characters that break a line or reverse the reading direction are refused.</summary>
    /// <param name="subject">What the value is, as it should read in a sentence.</param>
    /// <param name="value">The value.</param>
    /// <param name="error">The sentence, when the method returns <see langword="false"/>. It never contains the value.</param>
    /// <returns><see langword="true"/> when the value is acceptable.</returns>
    public static bool TryCheckText(string subject, string value, [NotNullWhen(false)] out string? error)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c) || BreaksDisplay(c))
            {
                error = "The " + subject + " contains a control character, which is not allowed.";
                return false;
            }
        }

        error = null;
        return true;
    }

    // Line and paragraph separators, and the characters that embed, override or isolate a writing direction. Log viewers and terminals act
    // on them, so an ID that holds one could show another line or read backwards. Plain direction marks stay legal: names in Arabic or Hebrew use them.
    private static bool BreaksDisplay(char c) => c is '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
