using System;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sinew.Messaging;

/// <summary>
/// The default codec: System.Text.Json driven by a source-generated <see cref="JsonTypeInfo{T}"/>, so encoding and decoding
/// use no reflection and are safe for trimming and Native AOT.
/// </summary>
/// <typeparam name="T">The message type.</typeparam>
/// <remarks>Internal because the registry builder creates it; a custom codec implements <see cref="IContractCodec{T}"/> instead.</remarks>
internal sealed class JsonContractCodec<T> : IContractCodec<T>
    where T : notnull
{
    private readonly JsonTypeInfo<T> _typeInfo;

    /// <summary>Creates a codec over generated metadata.</summary>
    /// <param name="typeInfo">The metadata from a <c>JsonSerializerContext</c>.</param>
    public JsonContractCodec(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
    }

    /// <inheritdoc />
    public string ContentType => "application/json";

    /// <inheritdoc />
    public void Encode(T message, IBufferWriter<byte> output)
    {
        using var writer = new Utf8JsonWriter(output);
        JsonSerializer.Serialize(writer, message, _typeInfo);
    }

    /// <inheritdoc />
    public T Decode(ReadOnlySequence<byte> payload)
    {
        var reader = new Utf8JsonReader(payload);
        return JsonSerializer.Deserialize(ref reader, _typeInfo)
            ?? throw new JsonException("The payload is the JSON value null, which is not a valid message.");
    }
}
