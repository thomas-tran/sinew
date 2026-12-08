using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sinew.AspNetCore;

internal static class JsonMetadata
{
    /// <summary>Finds the serializer metadata of <typeparamref name="T"/> and says what to do when the application's context lacks it.</summary>
    public static JsonTypeInfo<T> For<T>(JsonSerializerOptions options)
    {
        try
        {
#if NET11_0_OR_GREATER
            return options.GetTypeInfo<T>();
#else
            // The generic overload (CA2263) exists from .NET 11. Metadata for T is always a JsonTypeInfo<T>.
            return (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
#endif
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidOperationException(
                $"No System.Text.Json metadata for {typeof(T)}. Add it to the JsonSerializerContext you set with ConfigureHttpJsonOptions, or leave reflection-based serialization enabled.",
                ex);
        }
    }
}
