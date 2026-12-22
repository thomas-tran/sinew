using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>
/// Conformance cases for moving an outbox row to the quarantine and back (<see cref="IOutboxQuarantineStore"/>). Derive a test class and
/// implement <see cref="CreateStoreAsync"/>. Opt-in and separate from <see cref="StoreConformanceTests"/>, like the quarantine kit: a
/// store that does not offer it does not have to pass these, and a store that does must.
/// </summary>
public abstract class OutboxQuarantineStoreConformanceTests : IAsyncLifetime
{
    private const long Fence = 5;

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(30);

    /// <summary>The clock the store under test reads.</summary>
    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));

    /// <summary>The store under test, empty at the start of every case.</summary>
    protected IMessageStore Store => _store ?? throw new InvalidOperationException("The store is created in InitializeAsync.");

    private IMessageStore? _store;

    /// <summary>Creates an empty store that reads <paramref name="time"/>. It must implement <see cref="IOutboxQuarantineStore"/>.</summary>
    /// <param name="time">The clock.</param>
    /// <param name="ct">Cancels creation.</param>
    /// <returns>The store.</returns>
    protected abstract ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct);

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync(Time, CancellationToken.None);

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return default;
    }

    private IOutboxQuarantineStore OutboxQuarantine =>
        Store as IOutboxQuarantineStore ?? throw new InvalidOperationException($"{Store.GetType().Name} does not implement IOutboxQuarantineStore.");

    /// <summary>A parked row leaves the outbox and is recorded with every byte, and the rows after it stay claimed.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_parked_row_is_recorded_and_leaves_the_outbox()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("bad", tenant: "acme"), guard.Token);
        await StageAndCommit(Message("good"), guard.Token);
        var claimed = await Claim(guard.Token);
        var entry = Entry("q-1", claimed[0]);

        Assert.True(await OutboxQuarantine.QuarantineOutboxAsync(claimed[0], Fence, entry, guard.Token));

        var record = await Read("q-1", guard.Token);
        Assert.NotNull(record);
        Assert.Equal(QuarantineStatus.Active, record.Status);
        Assert.Equal(Time.GetUtcNow(), record.QuarantinedAt);
        Assert.Equal("acme", record.Entry.Tenant);
        Assert.Equal("bad", record.Entry.MessageId);
        Assert.Equal(entry.Consumer, record.Entry.Consumer);
        Assert.Equal(entry.Reason, record.Entry.Reason);
        Assert.Equal(entry.Description, record.Entry.Description);
        Assert.Equal(entry.Envelope, record.Entry.Envelope);
        Assert.Equal(entry.Payload, record.Entry.Payload);
        Assert.Equal(["good"], await ClaimableIds(guard.Token));
    }

    /// <summary>The other rows of the claim are untouched: the relay still holds them and can mark them sent.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_parking_a_row_keeps_the_claim_on_the_other_rows()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("bad"), guard.Token);
        await StageAndCommit(Message("good"), guard.Token);
        var claimed = await Claim(guard.Token);

        await OutboxQuarantine.QuarantineOutboxAsync(claimed[0], Fence, Entry("q-1", claimed[0]), guard.Token);

        Assert.Equal(1, await Store.MarkSentAsync([claimed[1]], Fence, guard.Token));
    }

    /// <summary>A relay that lost its lease moves nothing: the new owner holds the row now.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_row_claimed_by_a_newer_owner_is_not_parked()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("bad"), guard.Token);
        var stale = (await Claim(guard.Token))[0];
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", Fence + 1, 10, ClaimTtl), guard.Token);

        Assert.False(await OutboxQuarantine.QuarantineOutboxAsync(stale, Fence, Entry("q-1", stale), guard.Token));

        Assert.Null(await Read("q-1", guard.Token));
        Assert.Equal(["bad"], await ClaimableIds(guard.Token));
    }

    /// <summary>A row that was sent is not parked: the message is at the broker.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_sent_row_is_not_parked()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("sent"), guard.Token);
        var row = (await Claim(guard.Token))[0];
        await Store.MarkSentAsync([row], Fence, guard.Token);

        Assert.False(await OutboxQuarantine.QuarantineOutboxAsync(row, Fence, Entry("q-1", row), guard.Token));

        Assert.Null(await Read("q-1", guard.Token));
    }

    /// <summary>Parking the same row twice records it once.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_row_is_parked_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("bad"), guard.Token);
        var row = (await Claim(guard.Token))[0];

        Assert.True(await OutboxQuarantine.QuarantineOutboxAsync(row, Fence, Entry("q-1", row), guard.Token));
        Assert.False(await OutboxQuarantine.QuarantineOutboxAsync(row, Fence, Entry("q-2", row), guard.Token));

        Assert.Null(await Read("q-2", guard.Token));
    }

    /// <summary>The row is matched by its sequence, so another tenant's row with the same message ID and fence stays.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_leaves_another_tenants_row_with_the_same_id()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("same", tenant: "acme"), guard.Token);
        await StageAndCommit(Message("same", tenant: "globex"), guard.Token);
        var claimed = await Claim(guard.Token);

        await OutboxQuarantine.QuarantineOutboxAsync(claimed[0], Fence, Entry("q-1", claimed[0]), guard.Token);

        Assert.Equal(["globex"], (await Claim(guard.Token, Fence + 100)).Select(r => r.Message.Tenant));
    }

    /// <summary>
    /// A second row with the ID of a record that is still active is recorded too, without its message ID. Refusing it would leave the
    /// shard blocked, and deleting it without a record would lose it.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_second_row_with_the_id_of_an_active_record_is_recorded_without_the_id()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("bad"), guard.Token);
        var first = (await Claim(guard.Token))[0];
        await OutboxQuarantine.QuarantineOutboxAsync(first, Fence, Entry("q-1", first), guard.Token);
        await StageAndCommit(Message("bad"), guard.Token);
        var second = (await Claim(guard.Token))[0];

        Assert.True(await OutboxQuarantine.QuarantineOutboxAsync(second, Fence, Entry("q-2", second), guard.Token));

        Assert.Equal("bad", (await Read("q-1", guard.Token))!.Entry.MessageId);
        var record = await Read("q-2", guard.Token);
        Assert.NotNull(record);
        Assert.Null(record.Entry.MessageId);
        Assert.Equal(second.Message.Payload, record.Entry.Payload);
        Assert.Empty(await ClaimableIds(guard.Token));
    }

    /// <summary>A record that cannot be written leaves the row in the outbox: the move is one transaction.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_failed_record_leaves_the_row_in_the_outbox()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message("first"), guard.Token);
        await StageAndCommit(Message("second"), guard.Token);
        var claimed = await Claim(guard.Token);
        await OutboxQuarantine.QuarantineOutboxAsync(claimed[0], Fence, Entry("q-1", claimed[0]), guard.Token);

        // The quarantine ID is taken, so the second record cannot be written.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await OutboxQuarantine.QuarantineOutboxAsync(claimed[1], Fence, Entry("q-1", claimed[1]), guard.Token));

        Assert.Equal(["second"], await ClaimableIds(guard.Token));
        Assert.Equal("first", (await Read("q-1", guard.Token))!.Entry.MessageId);
    }

    /// <summary>A released row is in the outbox with its identity and bytes unchanged, is sent after the rows already there, and its record says who released it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_released_row_is_claimable_with_its_original_identity()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message("bad", tenant: "acme");
        await Park(message, "q-1", guard.Token);
        await StageAndCommit(Message("later"), guard.Token);

        var outcome = await OutboxQuarantine.ReleaseQuarantinedOutboxAsync("q-1", message, "operator", guard.Token);

        Assert.Equal(OutboxReleaseOutcome.Released, outcome);
        var record = await Read("q-1", guard.Token);
        Assert.Equal(QuarantineStatus.Replayed, record!.Status);
        Assert.Equal("operator", record.ResolvedBy);
        var claimed = await Claim(guard.Token, Fence + 100);
        Assert.Equal(["later", "bad"], claimed.Select(r => r.Message.MessageId));
        var released = claimed[1];
        Assert.Equal(0, released.Attempts);
        Assert.Equal("acme", released.Message.Tenant);
        Assert.Equal(message.MessageType, released.Message.MessageType);
        Assert.Equal(message.ContractVersion, released.Message.ContractVersion);
        Assert.Equal(message.Destination, released.Message.Destination);
        Assert.Equal(message.Topic, released.Message.Topic);
        Assert.Equal(message.OrderingKey, released.Message.OrderingKey);
        Assert.Equal(message.DueAt, released.Message.DueAt);
        Assert.Equal(message.Envelope, released.Message.Envelope);
        Assert.Equal(message.Payload, released.Message.Payload);
        Assert.Equal(message.PayloadHash, released.Message.PayloadHash);
    }

    /// <summary>A record is released once, and a discarded or unknown record not at all.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_record_that_is_not_active_is_not_released()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message("bad");
        await Park(message, "q-1", guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "operator", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        Assert.Equal(OutboxReleaseOutcome.NotActive, await OutboxQuarantine.ReleaseQuarantinedOutboxAsync("q-1", message, "operator", guard.Token));
        Assert.Equal(OutboxReleaseOutcome.NotActive, await OutboxQuarantine.ReleaseQuarantinedOutboxAsync("q-unknown", message, "operator", guard.Token));

        Assert.Empty(await ClaimableIds(guard.Token));
        Assert.Equal(QuarantineStatus.Discarded, (await Read("q-1", guard.Token))!.Status);
    }

    /// <summary>A message staged again under the parked ID keeps the record from being released, and the record stays active.</summary>
    /// <param name="sent">Whether that message was sent already.</param>
    /// <returns>A task.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxQuarantine_record_whose_id_is_in_the_outbox_again_is_not_released(bool sent)
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message("bad", tenant: "acme");
        await Park(message, "q-1", guard.Token);
        await StageAndCommit(message, guard.Token);
        if (sent)
        {
            await Store.MarkSentAsync(await Claim(guard.Token), Fence, guard.Token);
        }

        var outcome = await OutboxQuarantine.ReleaseQuarantinedOutboxAsync("q-1", message, "operator", guard.Token);

        Assert.Equal(OutboxReleaseOutcome.MessageIdInUse, outcome);
        Assert.Equal(QuarantineStatus.Active, (await Read("q-1", guard.Token))!.Status);
    }

    /// <summary>The same ID in another tenant does not stand in the way of a release.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task OutboxQuarantine_id_in_use_by_another_tenant_does_not_stop_a_release()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message("same", tenant: "acme");
        await Park(message, "q-1", guard.Token);
        await StageAndCommit(Message("same", tenant: "globex"), guard.Token);

        Assert.Equal(OutboxReleaseOutcome.Released, await OutboxQuarantine.ReleaseQuarantinedOutboxAsync("q-1", message, "operator", guard.Token));
    }

    private static IQuarantineTransaction Quarantine(IStoreTransaction tx) =>
        tx as IQuarantineTransaction ?? throw new InvalidOperationException($"{tx.GetType().Name} does not implement IQuarantineTransaction.");

    private OutboxMessage Message(string id, string? tenant = null) => new()
    {
        MessageId = id,
        Tenant = tenant,
        MessageType = "orders.order-placed",
        ContractVersion = 2,
        Destination = "orders",
        Topic = "orders/placed",
        OrderingKey = "order-7",
        Shard = 0,
        Envelope = new byte[] { 0xFF, 0xFE, 0, 1 },
        Payload = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray(),
        PayloadHash = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(),
        DueAt = Time.GetUtcNow(),
    };

    private static QuarantineEntry Entry(string id, ClaimedOutboxMessage row) => new()
    {
        QuarantineId = id,
        Tenant = row.Message.Tenant,
        Consumer = "relay",
        MessageId = row.Message.MessageId,
        Reason = RejectReason.UnreadableOutboxRow,
        Description = "The envelope is not valid JSON.",
        Envelope = new byte[] { 9, 8, 7, 0, 255 },
        Payload = row.Message.Payload,
    };

    private async Task StageAndCommit(OutboxMessage message, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        await tx.StageAsync(message, ct);
        await tx.CommitAsync(ct);
    }

    private ValueTask<IReadOnlyList<ClaimedOutboxMessage>> Claim(CancellationToken ct, long fence = Fence) =>
        Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", fence, 10, ClaimTtl), ct);

    // A claim under a much newer fence takes every unsent row, whoever holds it.
    private async Task<string[]> ClaimableIds(CancellationToken ct) =>
        [.. (await Claim(ct, Fence + 100)).Select(r => r.Message.MessageId)];

    private async Task Park(OutboxMessage message, string quarantineId, CancellationToken ct)
    {
        await StageAndCommit(message, ct);
        var row = Assert.Single(await Claim(ct));
        Assert.True(await OutboxQuarantine.QuarantineOutboxAsync(row, Fence, Entry(quarantineId, row), ct));
    }

    private async Task<QuarantineRecord?> Read(string id, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        return await Quarantine(tx).GetQuarantineAsync(id, ct);
    }
}
