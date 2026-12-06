using System;
using System.Diagnostics.CodeAnalysis;

namespace Sinew.Messaging;

/// <summary>
/// Identifies a scheduled message so it can be cancelled. It is the message ID the consumer sees, assigned when the message is
/// scheduled. Store it next to the entity the message belongs to; its string form is the plain GUID.
/// </summary>
/// <param name="Value">The message ID.</param>
public readonly record struct ScheduledMessageId(Guid Value)
{
    /// <summary>Reads the string form written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The ID.</returns>
    /// <exception cref="FormatException">The text is not a GUID.</exception>
    public static ScheduledMessageId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"'{text}' is not a scheduled message ID. Pass the value ToString() returned.");

    /// <summary>Reads the string form written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="id">The ID when the text is valid.</param>
    /// <returns><see langword="true"/> when the text is a valid ID.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out ScheduledMessageId id)
    {
        if (Guid.TryParseExact(text, "D", out var value))
        {
            id = new ScheduledMessageId(value);
            return true;
        }

        id = default;
        return false;
    }

    /// <summary>The ID as a lowercase GUID with hyphens.</summary>
    /// <returns>The string form.</returns>
    public override string ToString() => Value.ToString("D");
}
