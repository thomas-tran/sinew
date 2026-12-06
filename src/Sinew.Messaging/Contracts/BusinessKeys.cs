using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace Sinew.Messaging;

/// <summary>Finds the property a message type marks with <see cref="BusinessKeyAttribute"/>, once, when the contract is registered.</summary>
internal static class BusinessKeys
{
    /// <summary>
    /// Builds the reader of the business key for <typeparamref name="T"/>, or <see langword="null"/> when no property is marked. Reflection
    /// runs here at startup; each staged message then costs one <see cref="PropertyInfo.GetValue(object?)"/> call. The property metadata
    /// is kept for trimming by the annotation on the type parameter.
    /// </summary>
    public static Func<T, BusinessKey?>? Discover<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>()
        where T : notnull
    {
        PropertyInfo? marked = null;
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetCustomAttribute<BusinessKeyAttribute>(inherit: false) is null)
            {
                continue;
            }

            if (marked is not null)
            {
                throw new InvalidOperationException(
                    $"{typeof(T).FullName} marks both '{marked.Name}' and '{property.Name}' with [BusinessKey]. A message has one business key; keep the attribute on one property.");
            }

            if (property.GetMethod is null || property.GetIndexParameters().Length != 0)
            {
                throw new InvalidOperationException(
                    $"{typeof(T).FullName}.{property.Name} is marked with [BusinessKey] but is not a readable property without parameters.");
            }

            marked = property;
        }

        if (marked is null)
        {
            return null;
        }

        var name = marked.GetCustomAttribute<BusinessKeyAttribute>(inherit: false)?.Name ?? marked.Name;
        var reader = marked;
        return message => ToKey(name, reader.GetValue(message));
    }

    // A null or empty value means "no key", so a message that does not have one yet is not refused.
    private static BusinessKey? ToKey(string name, object? raw)
    {
        var text = raw switch
        {
            null => null,
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => raw.ToString(),
        };

        return string.IsNullOrEmpty(text) ? null : new BusinessKey(name, text);
    }
}
