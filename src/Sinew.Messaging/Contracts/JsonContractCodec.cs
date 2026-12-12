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

    // The reader a caller passes to Deserialize ignores the serializer options, so the context's own are applied here.
    private readonly JsonReaderOptions _readerOptions;

    /// <summary>Creates a codec over generated metadata.</summary>
    /// <param name="typeInfo">The metadata from a <c>JsonSerializerContext</c>.</param>
    public JsonContractCodec(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
        _readerOptions = new JsonReaderOptions
        {
            AllowTrailingCommas = typeInfo.Options.AllowTrailingCommas,
            CommentHandling = typeInfo.Options.ReadCommentHandling,
            MaxDepth = typeInfo.Options.MaxDepth,
        };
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
        var reader = new Utf8JsonReader(payload, _readerOptions);
        var message = JsonSerializer.Deserialize(ref reader, _typeInfo)
            ?? throw new JsonException("The payload is the JSON value null, which is not a valid message.");

        // Reading one value stops after it; a second value or other bytes behind it would be accepted unread. Whitespace is fine.
        if (reader.Read())
        {
            throw new JsonException("The payload has data after the JSON value.");
        }

        return message;
    }
}
