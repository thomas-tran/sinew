using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Sinew.Messaging;

/// <summary>Turns an outbox row the relay parked into a quarantine record that keeps the whole row, and back.</summary>
/// <remarks>
/// The record's envelope is ASCII JSON, because the runbook repairs it with the database's own JSON functions, and the reader accepts
/// what those functions write (reordered names, whitespace, line breaks in Base64).
/// </remarks>
internal static class ParkedOutboxRow
{
    /// <summary>The consumer name of these records. No subscription handles them; <see cref="QuarantineService"/> puts them back in the outbox.</summary>
    public const string Consumer = "sinew.outbox-relay";

    // A version the reader checks, so a later format is refused instead of guessed at.
    private const int Version = 1;

    public static QuarantineEntry ToEntry(string quarantineId, OutboxMessage row, string problem) => new()
    {
        QuarantineId = quarantineId,
        Tenant = row.Tenant,
        Consumer = Consumer,
        MessageId = row.MessageId,
        Reason = RejectReason.UnreadableOutboxRow,
        Description = problem,
        Envelope = Write(row),
        Payload = row.Payload,
    };

    public static bool Is(QuarantineEntry entry) =>
        entry is { Consumer: Consumer, Reason: RejectReason.UnreadableOutboxRow };

    public static bool TryRead(QuarantineEntry entry, [NotNullWhen(true)] out OutboxMessage? row)
    {
        row = null;
        try
        {
            using var document = JsonDocument.Parse(entry.Envelope);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Number(root, "v") != Version
                || Text(root, "messageId") is not { Length: > 0 } messageId
                || Text(root, "messageType") is not { } messageType
                || Number(root, "contractVersion") is not { } contractVersion
                || Text(root, "destination") is not { } destination
                || Number(root, "shard") is not { } shard
                || Text(root, "payloadHash") is not { } payloadHash
                || Text(root, "dueAt") is not { } dueAt
                || Text(root, "envelope") is not { } envelope)
            {
                return false;
            }

            row = new OutboxMessage
            {
                MessageId = messageId,
                Tenant = entry.Tenant,
                MessageType = messageType,
                ContractVersion = contractVersion,
                Destination = destination,
                Topic = Text(root, "topic"),
                OrderingKey = Text(root, "orderingKey"),
                Shard = shard,
                Envelope = Convert.FromBase64String(envelope),
                Payload = entry.Payload,
                PayloadHash = Convert.FromBase64String(payloadHash),
                DueAt = DateTimeOffset.Parse(dueAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    // The message ID is repeated here because the record's own is null when another active record holds it.
    private static byte[] Write(OutboxMessage row)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("messageId", row.MessageId);
            writer.WriteString("messageType", row.MessageType);
            writer.WriteNumber("contractVersion", row.ContractVersion);
            writer.WriteString("destination", row.Destination);
            WriteOptional(writer, "topic", row.Topic);
            WriteOptional(writer, "orderingKey", row.OrderingKey);
            writer.WriteNumber("shard", row.Shard);
            writer.WriteBase64String("payloadHash", row.PayloadHash.Span);
            writer.WriteString("dueAt", row.DueAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteBase64String("envelope", row.Envelope.Span);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
}
