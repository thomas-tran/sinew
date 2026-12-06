using System;
using System.IO.Hashing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="MessageStager"/>.</summary>
public sealed class MessageStagerOptions
{
    /// <summary>
    /// How many outbox shards rows are spread over. Rows with one ordering key (or one ID, without a key) always use the same shard,
    /// so per-key order holds. Changing the count after rows exist moves keys to other shards: drain the outbox first.
    /// </summary>
    public int Shards { get; set; } = 1;

    /// <summary>
    /// The wire profiles the relay uses, so a message a route profile cannot write is refused at staging. Defaults to CloudEvents
    /// everywhere. Must be the same set the relay uses.
    /// </summary>
    public WireProfiles? WireProfiles { get; set; }
}

/// <summary>Writes messages to the outbox inside the caller's store transaction.</summary>
public sealed class MessageStager
{
    private readonly MessageSerializer _serializer;
    private readonly WireProfiles _profiles;

    /// <summary>Creates a stager.</summary>
    /// <param name="serializer">Encodes messages and builds envelopes.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    public MessageStager(MessageSerializer serializer, MessageStagerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        _serializer = serializer;
        _profiles = options?.WireProfiles ?? new WireProfiles();
        Shards = options?.Shards ?? 1;
        ArgumentOutOfRangeException.ThrowIfLessThan(Shards, 1, nameof(options));
    }

    /// <summary>The number of outbox shards.</summary>
    public int Shards { get; }

    /// <summary>Encodes a message and writes it to the outbox. It is sent only if <paramref name="transaction"/> commits.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The message ID.</returns>
    public async ValueTask<string> StageAsync<T>(IStoreTransaction transaction, T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var serialized = await _serializer.SerializeAsync(message, options, ct).ConfigureAwait(false);

        // The span covers encoding and the store write. The envelope carries its context, so the relay and the consumer continue the trace.
        using var activity = MessagingActivities.StartCreate(serialized.Destination, serialized.Header.Id);
        var header = MessagingActivities.WithTraceContext(serialized.Header, activity);

        // The relay would fail on this row on every attempt and hold up its shard, so the caller is told now and the row is not staged.
        var profile = _profiles.For(serialized.Destination);
        if (profile.Validate(header, serialized.Payload) is { } problem)
        {
            throw new InvalidOperationException(
                $"Wire profile '{profile.Name}' of destination '{serialized.Destination}' cannot send contract '{header.Contract.Name}': {problem}");
        }

        var row = new OutboxMessage
        {
            MessageId = header.Id,
            Tenant = header.Tenant,
            MessageType = header.Contract.Name,
            ContractVersion = header.Contract.Version,
            Destination = serialized.Destination,
            Topic = header.Subject,
            OrderingKey = header.OrderingKey,
            Shard = ShardOf(header.Tenant, header.OrderingKey ?? header.Id, Shards),
            Envelope = EnvelopeFormat.Write(header),
            Payload = serialized.Payload,
            PayloadHash = serialized.PayloadHash,
            DueAt = serialized.DueAt,
        };
        try
        {
            await transaction.StageAsync(row, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (activity is not null)
        {
            activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            activity.AddException(ex);
            throw;
        }

        return header.Id;
    }

    /// <summary>The shard a tenant and key map to. Stable across processes and versions.</summary>
    /// <param name="tenant">The tenant, or <see langword="null"/>.</param>
    /// <param name="key">The ordering key.</param>
    /// <param name="shards">The shard count.</param>
    /// <returns>A shard number from zero to <paramref name="shards"/> minus one.</returns>
    public static int ShardOf(string? tenant, string key, int shards)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(shards, 1);
        if (shards == 1)
        {
            return 0;
        }

        var bytes = Encoding.UTF8.GetBytes((tenant ?? string.Empty) + "\n" + key);
        return (int)(XxHash64.HashToUInt64(bytes) % (ulong)shards);
    }
}
