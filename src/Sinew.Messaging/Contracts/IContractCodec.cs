using System.Buffers;

namespace Sinew.Messaging;

/// <summary>
/// Encodes and decodes the payload of one message contract. The payload is encoded once, at staging, into a buffer the
/// caller owns, and the resulting bytes are never touched again.
/// </summary>
/// <typeparam name="T">The message type.</typeparam>
public interface IContractCodec<T>
    where T : notnull
{
    /// <summary>The media type the codec writes and reads, for example <c>application/json</c>.</summary>
    string ContentType { get; }

    /// <summary>Writes <paramref name="message"/> to <paramref name="output"/>.</summary>
    /// <param name="message">The message to encode.</param>
    /// <param name="output">The destination buffer.</param>
    void Encode(T message, IBufferWriter<byte> output);

    /// <summary>Reads a message. Throws <see cref="System.Text.Json.JsonException"/> or <see cref="System.IO.InvalidDataException"/> when the bytes are not a valid payload. An <see cref="System.ArgumentException"/>, <see cref="System.FormatException"/> or <see cref="System.OverflowException"/> is read the same way; any other exception is treated as a fault and the message is redelivered.</summary>
    /// <param name="payload">The payload bytes.</param>
    /// <returns>The decoded message.</returns>
    T Decode(ReadOnlySequence<byte> payload);
}
