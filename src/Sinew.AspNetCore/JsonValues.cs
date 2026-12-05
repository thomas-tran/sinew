using System;
using System.Text.Json;

namespace Sinew.AspNetCore;

/// <summary>Turns the text of a route value or query parameter into the JSON token its target property expects.</summary>
internal static class JsonValues
{
    /// <summary>
    /// Booleans and numbers are written as JSON literals, everything else as a string, so the property's own
    /// converter parses it. A text that is not a valid literal makes the writer throw <see cref="ArgumentException"/>,
    /// which the caller reports as a bad request.
    /// </summary>
    public static void Write(Utf8JsonWriter writer, string text, Type propertyType)
    {
        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (IsLiteral(type))
        {
            writer.WriteRawValue(text);
        }
        else
        {
            writer.WriteStringValue(text);
        }
    }

    private static bool IsLiteral(Type type) =>
        type == typeof(bool)
        || type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(sbyte)
        || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(byte)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal);
}
