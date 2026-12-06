using System;
using System.Diagnostics.CodeAnalysis;

namespace Sinew.Messaging;

/// <summary>
/// Identifies a scheduled message so it can be cancelled. It is the message ID the consumer sees, assigned when the message is
/// scheduled. Store it next to the entity the message belongs to; its string form is the value itself.
/// </summary>
/// <remarks>
/// The value is text, not a GUID: message IDs are becoming opaque strings end to end, and a stored schedule ID must not need
/// a migration when that happens. Today every ID is a GUID in its hyphenated form; an ID that is not a GUID matches no message.
/// </remarks>
public readonly record struct ScheduledMessageId
{
    /// <summary>Creates an ID from the message ID text.</summary>
    /// <param name="value">The message ID.</param>
    /// <exception cref="ArgumentException">The value is null or empty.</exception>
    public ScheduledMessageId(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        Value = value;
    }

    /// <summary>The message ID as text. <see langword="null"/> only for <c>default</c>, which cancels nothing.</summary>
    public string? Value { get; }

    /// <summary>Reads the string form written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The ID.</returns>
    /// <exception cref="FormatException">The text is null or empty.</exception>
    public static ScheduledMessageId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException("A scheduled message ID cannot be empty. Pass the value ToString() returned.");

    /// <summary>Reads the string form written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="id">The ID when the text is not empty.</param>
    /// <returns><see langword="true"/> when the text is a usable ID.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out ScheduledMessageId id)
    {
        if (string.IsNullOrEmpty(text))
        {
            id = default;
            return false;
        }

        id = new ScheduledMessageId(text);
        return true;
    }

    /// <summary>The ID text.</summary>
    /// <returns>The string form.</returns>
    public override string ToString() => Value ?? string.Empty;
}
