using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>
/// The bytes of one queue message: a format byte, the length of the header JSON as a big-endian 32-bit integer, the headers as a
/// JSON object of strings, then the payload bytes unchanged. The queue client Base64-encodes the whole frame, which is why a
/// frame may be at most 48 KiB: its Base64 form is then at most 64 KiB, the service limit.
/// </summary>
/// <remarks>
/// One binary frame instead of a JSON document with a Base64 payload field: the payload is encoded once, not twice, and the
/// headers cost their own length plus the Base64 expansion, nothing more. The format byte lets a later layout coexist.
/// </remarks>
internal static class MessageFrame
{
    public const int MaxFrameBytes = 48 * 1024;

    private const byte FormatVersion = 1;
    private const int PrefixBytes = 1 + sizeof(int);

    public static byte[] Encode(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> payload)
    {
        var json = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(json))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in headers)
            {
                writer.WriteString(name, value);
            }

            writer.WriteEndObject();
        }

        var frame = new byte[PrefixBytes + json.WrittenCount + payload.Length];
        frame[0] = FormatVersion;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), json.WrittenCount);
        json.WrittenSpan.CopyTo(frame.AsSpan(PrefixBytes));
        payload.CopyTo(frame.AsSpan(PrefixBytes + json.WrittenCount));
        return frame;
    }

    public static bool TryDecode(
        ReadOnlyMemory<byte> frame,
        [NotNullWhen(true)] out IReadOnlyDictionary<string, string>? headers,
        out ReadOnlyMemory<byte> payload,
        [NotNullWhen(false)] out string? error)
    {
        headers = null;
        payload = default;
        if (frame.Length < PrefixBytes || frame.Span[0] != FormatVersion)
        {
            error = "The message is not a Sinew frame: the format byte is missing or unknown.";
            return false;
        }

        var headerLength = BinaryPrimitives.ReadInt32BigEndian(frame.Span.Slice(1, sizeof(int)));
        if (headerLength < 0 || headerLength > frame.Length - PrefixBytes)
        {
            error = "The message is not a complete Sinew frame: the header length runs past the end.";
            return false;
        }

        if (!TryReadHeaders(frame.Slice(PrefixBytes, headerLength), out var parsed))
        {
            error = "The message is not a Sinew frame: the headers are not a JSON object of strings.";
            return false;
        }

        headers = parsed;
        payload = frame[(PrefixBytes + headerLength)..];
        error = null;
        return true;
    }

    private static bool TryReadHeaders(ReadOnlyMemory<byte> json, [NotNullWhen(true)] out Dictionary<string, string>? headers)
    {
        headers = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                parsed[property.Name] = property.Value.GetString() ?? "";
            }

            headers = parsed;
            return true;
        }
        // JsonDocument checks the syntax only; reading a string that holds invalid UTF-8 or half a surrogate pair throws the second type.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
