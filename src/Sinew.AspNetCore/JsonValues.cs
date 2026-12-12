using System;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Sinew.AspNetCore;

/// <summary>Turns the text of a route value or query parameter into the JSON token its target property expects.</summary>
internal static class JsonValues
{
    /// <summary>Simple values, and arrays of them, can be spelled in a query string.</summary>
    public static bool IsQueryBindable(Type propertyType) =>
        propertyType.IsArray && propertyType.GetElementType() is { } element
            ? IsSimple(Unwrap(element))
            : IsSimple(Unwrap(propertyType));

    /// <summary>
    /// Writes <paramref name="text"/> as the JSON token that <paramref name="propertyType"/> expects. Returns
    /// <see langword="false"/> when the text is not a valid literal for a number or boolean property. An enum written
    /// as digits is a number, which the default enum handling reads; a name stays a string, which needs a string enum converter.
    /// </summary>
    public static bool TryWrite(Utf8JsonWriter writer, string text, Type propertyType)
    {
        var type = Unwrap(propertyType);
        if (type == typeof(bool))
        {
            return TryWriteBoolean(writer, text);
        }

        if (!IsLiteral(type) && !(type.IsEnum && IsInteger(text)))
        {
            writer.WriteStringValue(text);
            return true;
        }

        try
        {
            writer.WriteRawValue(text);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            // Utf8JsonWriter validates raw values and rejects text that is not a JSON literal, such as "abc" or "1,2".
            return false;
        }
    }

    private static bool TryWriteBoolean(Utf8JsonWriter writer, string text)
    {
        if (!bool.TryParse(text, out var value))
        {
            return false;
        }

        writer.WriteBooleanValue(value);
        return true;
    }

    private static bool IsInteger(string text) => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) || ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// Writes the values of one query parameter: an array for an array property, otherwise the single value.
    /// Several values for a property that holds one are ambiguous and are refused.
    /// </summary>
    public static bool TryWriteValues(Utf8JsonWriter writer, StringValues values, Type propertyType)
    {
        if (propertyType.IsArray && propertyType.GetElementType() is { } elementType)
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                if (!TryWrite(writer, value ?? string.Empty, elementType))
                {
                    return false;
                }
            }

            writer.WriteEndArray();
            return true;
        }

        return values.Count == 1 && TryWrite(writer, values[0] ?? string.Empty, propertyType);
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsLiteral(Type type) =>
        type == typeof(bool)
        || type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(sbyte)
        || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(byte)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private static bool IsSimple(Type type) =>
        IsLiteral(type)
        || type.IsEnum
        || type == typeof(string) || type == typeof(char) || type == typeof(Guid)
        || type == typeof(DateTimeOffset) || type == typeof(DateTime) || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
}
