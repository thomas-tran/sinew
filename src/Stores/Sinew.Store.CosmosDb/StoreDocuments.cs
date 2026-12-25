using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb;

internal static class DocumentType
{
    public const string Sequence = "sequence";
    public const string Outbox = "outbox";
    public const string Inbox = "inbox";
    public const string Saga = "saga";
    public const string Receipt = "receipt";
    public const string Quarantine = "quarantine";
    public const string Recurring = "recurring";
    public const string Lease = "lease";
    public const string Lock = "lock";
    public const string Commit = "commit";
}

internal abstract class StoreDocument
{
    public required string Id { get; init; }

    public abstract string SinewType { get; }

    /// <summary>The transaction that last wrote the document, so a commit whose response was lost can be recognised.</summary>
    public string? CommitId { get; set; }

    [JsonPropertyName("_etag")]
    public string? ETag { get; init; }
}

internal sealed class SequenceDocument : StoreDocument
{
    public override string SinewType => DocumentType.Sequence;

    public required long Value { get; init; }
}

internal sealed class OutboxDocument : StoreDocument
{
    public override string SinewType => DocumentType.Outbox;

    public required string Tenant { get; init; }

    public required string MessageId { get; init; }

    public required string MessageType { get; init; }

    public required int ContractVersion { get; init; }

    public required string Destination { get; init; }

    public string? Topic { get; init; }

    public string? OrderingKey { get; init; }

    public required int Shard { get; init; }

    public required ReadOnlyMemory<byte> Envelope { get; init; }

    public required ReadOnlyMemory<byte> Payload { get; init; }

    public required ReadOnlyMemory<byte> PayloadHash { get; init; }

    public required DateTimeOffset DueAt { get; init; }

    public long Sequence { get; set; }

    /// <summary>
    /// Shard and sequence as sortable text, only while the row is unsent. One property serves the filter and the order of a claim, so the
    /// claim needs no composite index, and sent rows cost it nothing.
    /// </summary>
    public string? ClaimKey { get; set; }

    /// <summary>When the claim ends. Empty sorts before every time, so a row that was never claimed is free.</summary>
    public string ClaimUntil { get; init; } = "";

    public long? ClaimFence { get; init; }

    public string? ClaimOwner { get; init; }

    /// <summary>Until when a transaction that cancelled the row, and has not committed, keeps claims away from it.</summary>
    public string HeldUntil { get; init; } = "";

    public string? HeldBy { get; init; }

    /// <summary>The claim or settlement that last changed the row, so one whose response was lost can be recognised.</summary>
    public string? OperationId { get; init; }

    public int Attempts { get; init; }

    public string? LastError { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public static string ClaimKeyPrefix(int shard) => shard.ToString("D10", CultureInfo.InvariantCulture) + ":";

    public static string ClaimKeyOf(int shard, long sequence) => ClaimKeyPrefix(shard) + sequence.ToString("D19", CultureInfo.InvariantCulture);

    // The bytes are copied, here and in the other documents: they are written at commit, and the caller may reuse its buffers before.
    public static OutboxDocument From(OutboxMessage message) => new()
    {
        Id = DocumentId.Outbox(message.Tenant, message.MessageId),
        Tenant = message.Tenant ?? "",
        MessageId = message.MessageId,
        MessageType = message.MessageType,
        ContractVersion = message.ContractVersion,
        Destination = message.Destination,
        Topic = message.Topic,
        OrderingKey = message.OrderingKey,
        Shard = message.Shard,
        Envelope = message.Envelope.ToArray(),
        Payload = message.Payload.ToArray(),
        PayloadHash = message.PayloadHash.ToArray(),
        DueAt = message.DueAt,
    };

    public ClaimedOutboxMessage ToClaimed() => new(
        new OutboxMessage
        {
            MessageId = MessageId,
            Tenant = Tenant.Length == 0 ? null : Tenant,
            MessageType = MessageType,
            ContractVersion = ContractVersion,
            Destination = Destination,
            Topic = Topic,
            OrderingKey = OrderingKey,
            Shard = Shard,
            Envelope = Envelope,
            Payload = Payload,
            PayloadHash = PayloadHash,
            DueAt = DueAt,
        },
        Sequence,
        Attempts);
}

internal sealed class InboxDocument : StoreDocument
{
    public override string SinewType => DocumentType.Inbox;

    public required string Tenant { get; init; }

    public required string Consumer { get; init; }

    public required string MessageId { get; init; }

    public required ReadOnlyMemory<byte> PayloadHash { get; init; }

    public required DateTimeOffset HandledAt { get; init; }
}

internal sealed class SagaDocument : StoreDocument
{
    public override string SinewType => DocumentType.Saga;

    public required string Tenant { get; init; }

    public required string SagaType { get; init; }

    public required string CorrelationId { get; init; }

    public required Guid SagaId { get; init; }

    public required int Version { get; init; }

    public required SagaStatus Status { get; init; }

    public required int StateSchemaVersion { get; init; }

    public required ReadOnlyMemory<byte> State { get; init; }

    public required IReadOnlyList<string> RecentMessageIds { get; init; }

    public string? TimeoutId { get; init; }

    public int TimeoutGeneration { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public DateTimeOffset? PurgeAfter { get; init; }

    public static SagaDocument From(SagaRecord record, int version) => new()
    {
        Id = DocumentId.Saga(record.Key),
        Tenant = record.Key.Tenant ?? "",
        SagaType = record.Key.SagaType,
        CorrelationId = record.Key.CorrelationId,
        SagaId = record.Id,
        Version = version,
        Status = record.Status,
        StateSchemaVersion = record.StateSchemaVersion,
        State = record.State.ToArray(),
        RecentMessageIds = [.. record.RecentMessageIds],
        TimeoutId = record.TimeoutId,
        TimeoutGeneration = record.TimeoutGeneration,
        CompletedAt = record.CompletedAt,
        PurgeAfter = record.PurgeAfter,
    };

    public SagaRecord ToRecord() => new()
    {
        Key = new SagaKey(Tenant.Length == 0 ? null : Tenant, SagaType, CorrelationId),
        Id = SagaId,
        Version = Version,
        Status = Status,
        StateSchemaVersion = StateSchemaVersion,
        State = State,
        RecentMessageIds = RecentMessageIds,
        TimeoutId = TimeoutId,
        TimeoutGeneration = TimeoutGeneration,
        CompletedAt = CompletedAt,
        PurgeAfter = PurgeAfter,
    };
}

internal sealed class ReceiptDocument : StoreDocument
{
    public override string SinewType => DocumentType.Receipt;

    public required string Tenant { get; init; }

    public required string Scope { get; init; }

    public required string Key { get; init; }

    public required ReadOnlyMemory<byte> RequestHash { get; init; }

    public ReadOnlyMemory<byte>? Result { get; set; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class QuarantineDocument : StoreDocument
{
    public override string SinewType => DocumentType.Quarantine;

    public required string QuarantineId { get; init; }

    public required string Tenant { get; init; }

    public required string Consumer { get; init; }

    public string? MessageId { get; init; }

    public required string Reason { get; init; }

    public string? Description { get; init; }

    public int DeliveryCount { get; init; }

    public ReadOnlyMemory<byte> Envelope { get; init; }

    public ReadOnlyMemory<byte> Payload { get; init; }

    public required DateTimeOffset QuarantinedAt { get; init; }

    /// <summary>Time and ID in one property, so a listing is ordered by both without a composite index.</summary>
    public required string ListKey { get; init; }

    /// <summary>Tenant, consumer and message ID as one hash, only while the record is active.</summary>
    public string? ActiveKey { get; set; }

    public QuarantineStatus Status { get; set; }

    public DateTimeOffset? ResolvedAt { get; set; }

    public string? ResolvedBy { get; set; }

    public string? ResolutionNote { get; set; }

    public static QuarantineDocument From(QuarantineEntry entry, DateTimeOffset now) => new()
    {
        Id = DocumentId.Quarantine(entry.QuarantineId),
        QuarantineId = entry.QuarantineId,
        Tenant = entry.Tenant ?? "",
        Consumer = entry.Consumer,
        MessageId = entry.MessageId,
        Reason = entry.Reason,
        Description = entry.Description,
        DeliveryCount = entry.DeliveryCount,
        Envelope = entry.Envelope.ToArray(),
        Payload = entry.Payload.ToArray(),
        QuarantinedAt = now,
        ListKey = StoreTime.Text(now) + "|" + entry.QuarantineId,
        ActiveKey = entry.MessageId is null ? null : DocumentId.ActiveQuarantine(entry.Tenant, entry.Consumer, entry.MessageId),
    };

    public QuarantineRecord ToRecord(bool includeEnvelopeAndPayload = true) => new(
        new QuarantineEntry
        {
            QuarantineId = QuarantineId,
            Tenant = Tenant.Length == 0 ? null : Tenant,
            Consumer = Consumer,
            MessageId = MessageId,
            Reason = Reason,
            Description = Description,
            DeliveryCount = DeliveryCount,
            Envelope = includeEnvelopeAndPayload ? Envelope : default,
            Payload = includeEnvelopeAndPayload ? Payload : default,
        },
        QuarantinedAt,
        Status,
        ResolvedAt,
        ResolvedBy,
        ResolutionNote);
}

internal sealed class RecurringDocument : StoreDocument
{
    public override string SinewType => DocumentType.Recurring;

    public required string Name { get; init; }

    public required string Schedule { get; init; }

    public required DateTimeOffset NextDue { get; init; }

    public DateTimeOffset? LastFiredDue { get; init; }

    public required int Version { get; init; }

    /// <summary>Due time and name in one property, so a listing is ordered by both without a composite index.</summary>
    public string DueKey => StoreTime.Text(NextDue) + "|" + Name;

    public static RecurringDocument From(RecurringRecord record) => new()
    {
        Id = DocumentId.Recurring(record.Name),
        Name = record.Name,
        Schedule = record.Schedule,
        NextDue = record.NextDue,
        LastFiredDue = record.LastFiredDue,
        Version = record.Version,
    };

    public RecurringRecord ToRecord() => new(Name, Schedule, NextDue, LastFiredDue, Version);
}

internal sealed class LeaseDocument : StoreDocument
{
    public override string SinewType => DocumentType.Lease;

    public required string Resource { get; init; }

    public required string Owner { get; init; }

    public required long Token { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>The call that last wrote the lease, so one whose response was lost can be recognised.</summary>
    public required string OperationId { get; init; }
}

internal sealed class LockDocument : StoreDocument
{
    public override string SinewType => DocumentType.Lock;

    public required string Owner { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Seconds after which Cosmos DB deletes a lock whose holder crashed. Works when the container has a time to live of -1.</summary>
    public required int Ttl { get; init; }
}

internal sealed class CommitDocument : StoreDocument
{
    public override string SinewType => DocumentType.Commit;

    public required int Ttl { get; init; }
}

/// <summary>A document's ID and version, for the reads that need nothing else.</summary>
internal sealed class DocumentVersion
{
    public required string Id { get; init; }

    [JsonPropertyName("_etag")]
    public required string ETag { get; init; }
}

/// <summary>
/// Document IDs. Cosmos DB refuses <c>/ \ ? #</c> in an ID and limits its length, while message IDs, keys and tenants are free text, so
/// an ID is the SHA-256 of its parts. Each part is hashed with its length, so no two lists of parts give the same bytes.
/// </summary>
internal static class DocumentId
{
    public const string Sequence = "sinew-sequence";

    public static string Outbox(string? tenant, string messageId) => Of(DocumentType.Outbox, tenant, messageId);

    public static string Inbox(string? tenant, string consumer, string messageId) => Of(DocumentType.Inbox, tenant, consumer, messageId);

    public static string Saga(SagaKey key) => Of(DocumentType.Saga, key.Tenant, key.SagaType, key.CorrelationId);

    public static string Receipt(ReceiptKey key) => Of(DocumentType.Receipt, key.Tenant, key.Scope, key.Key);

    public static string Quarantine(string quarantineId) => Of(DocumentType.Quarantine, quarantineId);

    public static string ActiveQuarantine(string? tenant, string consumer, string messageId) => Of("active", tenant, consumer, messageId);

    public static string Recurring(string name) => Of(DocumentType.Recurring, name);

    public static string Lease(string resource) => Of(DocumentType.Lease, resource);

    public static string Lock(string lockedId) => "sinew-lock-" + lockedId["sinew-".Length..];

    public static string Commit(string commitId) => "sinew-commit-" + commitId;

    private static string Of(string type, params ReadOnlySpan<string?> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part ?? "");
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        return $"sinew-{type}-{Base64Url.EncodeToString(hash.GetHashAndReset())}";
    }
}

/// <summary>Times as fixed-width UTC text, which Cosmos DB compares and sorts as strings.</summary>
internal static class StoreTime
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public static string Text(DateTimeOffset time) => time.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    public static DateTimeOffset Parse(string text) =>
        DateTimeOffset.ParseExact(text, Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

internal sealed class StoreTimeConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        StoreTime.Parse(reader.GetString() ?? throw new JsonException("A time in a store document is null."));

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(StoreTime.Text(value));
}

internal static class StoreDocuments
{
    /// <summary>Every property name of the store's documents.</summary>
    public static FrozenSet<string> PropertyNames { get; } =
        new[]
        {
            typeof(SequenceDocument), typeof(OutboxDocument), typeof(InboxDocument), typeof(SagaDocument), typeof(ReceiptDocument),
            typeof(QuarantineDocument), typeof(RecurringDocument), typeof(LeaseDocument), typeof(LockDocument), typeof(CommitDocument),
        }
        .SelectMany(static type => TypeInfo(type).Properties)
        .Select(static property => property.Name)
        .ToFrozenSet(StringComparer.Ordinal);

    public static JsonTypeInfo TypeInfo(Type type) =>
        StoreJson.Default.GetTypeInfo(type) ?? throw new InvalidOperationException($"{type.Name} is not a document of the store.");

    public static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)TypeInfo(typeof(T));
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(StoreTimeConverter)])]
[JsonSerializable(typeof(SequenceDocument))]
[JsonSerializable(typeof(OutboxDocument))]
[JsonSerializable(typeof(InboxDocument))]
[JsonSerializable(typeof(SagaDocument))]
[JsonSerializable(typeof(ReceiptDocument))]
[JsonSerializable(typeof(QuarantineDocument))]
[JsonSerializable(typeof(RecurringDocument))]
[JsonSerializable(typeof(LeaseDocument))]
[JsonSerializable(typeof(LockDocument))]
[JsonSerializable(typeof(CommitDocument))]
[JsonSerializable(typeof(WitnessDocument))]
[JsonSerializable(typeof(DocumentVersion))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
internal sealed partial class StoreJson : JsonSerializerContext;
