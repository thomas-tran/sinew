using System;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

// The mapped shape of each table the store owns. Only OutboxRow is written through the change tracker (a joined transaction adds
// one per staged message so the application's own SaveChanges writes it). The others are mapped so the model describes every
// table the store reads and writes, and a test reads each column through EF to prove the model and the DDL script agree.
// Message IDs are text on both providers (see MessageIds): an ID is an opaque string on the wire, and one representation
// serves both providers. SQL Server uses a binary collation so IDs compare exactly.

internal sealed class OutboxRow
{
    public long? Sequence { get; set; }

    public string MessageId { get; set; } = string.Empty;

    public string Tenant { get; set; } = string.Empty;

    public string MessageType { get; set; } = string.Empty;

    public int ContractVersion { get; set; }

    public string Destination { get; set; } = string.Empty;

    public string? Topic { get; set; }

    public string? OrderingKey { get; set; }

    public int Shard { get; set; }

    public byte[] Envelope { get; set; } = [];

    public byte[] Payload { get; set; } = [];

    public byte[] PayloadHash { get; set; } = [];

    public DateTimeOffset DueAt { get; set; }

    public short Status { get; set; }

    public string? ClaimOwner { get; set; }

    public long? ClaimFence { get; set; }

    public DateTimeOffset? ClaimUntil { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }

    // When the relay marked the row sent. Retention counts from it; null until then.
    public DateTimeOffset? SentAt { get; set; }

    // Position of the row in staging order. EF Core writes a batch of inserts sorted by primary key, not in the order the rows were
    // added, so two messages of one unit of work (one ordering key) would otherwise reach the database in ID order. The counter is
    // process-wide and only ever grows, which is all the order within one transaction needs.
    public long StageOrdinal { get; set; }

    private static long s_ordinal;

    public static long NextOrdinal() => System.Threading.Interlocked.Increment(ref s_ordinal);

    public static OutboxRow From(OutboxMessage message) => new()
    {
        MessageId = message.MessageId,
        Tenant = message.Tenant ?? string.Empty,
        MessageType = message.MessageType,
        ContractVersion = message.ContractVersion,
        Destination = message.Destination,
        Topic = message.Topic,
        OrderingKey = message.OrderingKey,
        Shard = message.Shard,
        Envelope = Db.AsArray(message.Envelope),
        Payload = Db.AsArray(message.Payload),
        PayloadHash = Db.AsArray(message.PayloadHash),
        DueAt = message.DueAt.ToUniversalTime(),
        StageOrdinal = NextOrdinal(),
    };
}

internal sealed class InboxRow
{
    public string Tenant { get; set; } = string.Empty;

    public string Consumer { get; set; } = string.Empty;

    public string MessageId { get; set; } = string.Empty;

    public byte[] PayloadHash { get; set; } = [];

    public DateTimeOffset HandledAt { get; set; }
}

internal sealed class QuarantineRow
{
    public string QuarantineId { get; set; } = string.Empty;

    public string Tenant { get; set; } = string.Empty;

    public string Consumer { get; set; } = string.Empty;

    public string? MessageId { get; set; }

    public string Reason { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int DeliveryCount { get; set; }

    public byte[] Envelope { get; set; } = [];

    public byte[] Payload { get; set; } = [];

    public DateTimeOffset QuarantinedAt { get; set; }

    public short Status { get; set; }

    public DateTimeOffset? ResolvedAt { get; set; }

    public string? ResolvedBy { get; set; }

    public string? ResolutionNote { get; set; }
}

internal sealed class SagaRow
{
    public string Tenant { get; set; } = string.Empty;

    public string SagaType { get; set; } = string.Empty;

    public string CorrelationId { get; set; } = string.Empty;

    public string Id { get; set; } = string.Empty;

    public int Version { get; set; }

    public short Status { get; set; }

    public int StateSchemaVersion { get; set; }

    public byte[] State { get; set; } = [];

    public string RecentMessageIds { get; set; } = "[]";

    public string? TimeoutId { get; set; }

    public int TimeoutGeneration { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? PurgeAfter { get; set; }
}

internal sealed class ReceiptRow
{
    public string Tenant { get; set; } = string.Empty;

    public string Scope { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public byte[] RequestHash { get; set; } = [];

    public byte[]? Result { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class RecurringRow
{
    public string Name { get; set; } = string.Empty;

    public string Schedule { get; set; } = string.Empty;

    public DateTimeOffset NextDue { get; set; }

    public DateTimeOffset? LastFiredDue { get; set; }

    public int Version { get; set; }
}

internal sealed class LeaseRow
{
    public string Resource { get; set; } = string.Empty;

    public string Owner { get; set; } = string.Empty;

    public long Fence { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
