using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Sinew.Messaging;

/// <summary>
/// Turns what a transport delivered (headers and broker properties) into the opaque bytes a quarantine record keeps, and back, so a
/// replay can run the message through the same wire profile as the first delivery. The payload is stored separately, as received.
/// </summary>
internal static class QuarantineEnvelope
{
    // A version the reader checks, so a later format is refused instead of guessed at.
    private const int Version = 1;

    public static byte[] Write(IncomingEnvelope envelope)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteStartObject("headers");
            foreach (var (key, value) in envelope.Headers)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
            WriteOptional(writer, "partition", envelope.Partition);
            if (envelope.Offset is { } offset)
            {
                writer.WriteNumber("offset", offset);
            }

            WriteOptional(writer, "enqueuedAt", envelope.EnqueuedAt?.ToString("O", CultureInfo.InvariantCulture));
            WriteOptional(writer, "nativeMessageId", envelope.NativeMessageId);
            WriteOptional(writer, "nativeCorrelationId", envelope.NativeCorrelationId);
            WriteOptional(writer, "nativeSubject", envelope.NativeSubject);
            WriteOptional(writer, "nativeRoutingKey", envelope.NativeRoutingKey);
            WriteOptional(writer, "nativeContentType", envelope.NativeContentType);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    public static bool TryRead(ReadOnlyMemory<byte> stored, ReadOnlyMemory<byte> payload, int deliveryCount, IReceivedMessage received, out IncomingEnvelope envelope)
    {
        envelope = null!;
        try
        {
            using var document = JsonDocument.Parse(stored);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != Version
                || !root.TryGetProperty("headers", out var headersElement) || headersElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in headersElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                headers[property.Name] = property.Value.GetString()!;
            }

            DateTimeOffset? enqueued = ReadString(root, "enqueuedAt") is { } text
                ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                : null;
            envelope = new IncomingEnvelope
            {
                Headers = headers,
                Payload = payload,
                DeliveryCount = deliveryCount,
                Partition = ReadString(root, "partition"),
                Offset = root.TryGetProperty("offset", out var offset) && offset.ValueKind == JsonValueKind.Number ? offset.GetInt64() : null,
                EnqueuedAt = enqueued,
                NativeMessageId = ReadString(root, "nativeMessageId"),
                NativeCorrelationId = ReadString(root, "nativeCorrelationId"),
                NativeSubject = ReadString(root, "nativeSubject"),
                NativeRoutingKey = ReadString(root, "nativeRoutingKey"),
                NativeContentType = ReadString(root, "nativeContentType"),
                Received = received,
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
