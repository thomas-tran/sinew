using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>
/// Conformance cases for the quarantine (<see cref="IQuarantineTransaction"/>). Derive a test class and implement
/// <see cref="CreateStoreAsync"/>. Opt-in and separate from <see cref="StoreConformanceTests"/>, like the receipt and recurring kits: a
/// store with no quarantine yet does not have to pass these, and a store that has one must.
/// </summary>
public abstract class QuarantineStoreConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    /// <summary>The clock the store under test reads.</summary>
    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));

    /// <summary>The store under test, empty at the start of every case.</summary>
    protected IMessageStore Store => _store ?? throw new InvalidOperationException("The store is created in InitializeAsync.");

    private IMessageStore? _store;

    /// <summary>Creates an empty store that reads <paramref name="time"/>.</summary>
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

    private static IQuarantineTransaction Quarantine(IStoreTransaction tx) =>
        tx as IQuarantineTransaction ?? throw new InvalidOperationException($"{tx.GetType().Name} does not implement IQuarantineTransaction.");

    private static QuarantineEntry Entry(
        string id = "q-1", string consumer = "inventory", string? messageId = "m-1", string reason = "NoHandler", string? tenant = null) => new()
    {
        QuarantineId = id,
        Tenant = tenant,
        Consumer = consumer,
        MessageId = messageId,
        Reason = reason,
        Description = "No handler for OrderPlaced.",
        DeliveryCount = 3,
        Envelope = new byte[] { 9, 8, 7, 0, 255 },
        Payload = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray(),
    };

    private async Task<bool> AddAndCommit(QuarantineEntry entry, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        var added = await Quarantine(tx).AddQuarantineAsync(entry, ct);
        await tx.CommitAsync(ct);
        return added;
    }

    private async Task<QuarantineRecord?> Read(string id, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        return await Quarantine(tx).GetQuarantineAsync(id, ct);
    }

    private async Task<QuarantineRecord[]> ListAll(QuarantineQuery query, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        return (await Quarantine(tx).ListQuarantineAsync(query, ct)).ToArray();
    }

    /// <summary>A committed entry reads back with every field, as active, stamped with the store's clock.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_committed_entry_reads_back_with_every_field()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Entry(tenant: "acme");

        Assert.True(await AddAndCommit(entry, guard.Token));
        var record = await Read("q-1", guard.Token);

        Assert.NotNull(record);
        Assert.Equal(QuarantineStatus.Active, record.Status);
        Assert.Equal(Time.GetUtcNow(), record.QuarantinedAt);
        Assert.Null(record.ResolvedAt);
        Assert.Equal("acme", record.Entry.Tenant);
        Assert.Equal("inventory", record.Entry.Consumer);
        Assert.Equal("m-1", record.Entry.MessageId);
        Assert.Equal("NoHandler", record.Entry.Reason);
        Assert.Equal("No handler for OrderPlaced.", record.Entry.Description);
        Assert.Equal(3, record.Entry.DeliveryCount);
        Assert.Equal(entry.Envelope, record.Entry.Envelope);
        Assert.Equal(entry.Payload, record.Entry.Payload);
    }

    /// <summary>A missing tenant and a missing description and message ID read back as missing, not as empty text.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_entry_without_tenant_message_id_or_description_reads_back_as_null()
    {
        using var guard = new CancellationTokenSource(Guard);

        await AddAndCommit(Entry(messageId: null) with { Description = null }, guard.Token);
        var record = await Read("q-1", guard.Token);

        Assert.NotNull(record);
        Assert.Null(record.Entry.Tenant);
        Assert.Null(record.Entry.MessageId);
        Assert.Null(record.Entry.Description);
    }

    /// <summary>A rolled back add leaves nothing, so a quarantine write is as atomic as the transaction around it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_entry_added_in_a_rolled_back_transaction_leaves_nothing()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).AddQuarantineAsync(Entry(), guard.Token);
        }

        Assert.Null(await Read("q-1", guard.Token));
    }

    /// <summary>A transaction reads its own uncommitted add.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_transaction_reads_its_own_add()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using var tx = await Store.BeginTransactionAsync(guard.Token);

        await Quarantine(tx).AddQuarantineAsync(Entry(), guard.Token);

        Assert.NotNull(await Quarantine(tx).GetQuarantineAsync("q-1", guard.Token));
    }

    /// <summary>A message redelivered after its quarantine was written is not quarantined twice.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_second_add_for_an_active_message_is_not_added()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-1"), guard.Token);

        var second = await AddAndCommit(Entry(id: "q-2"), guard.Token);

        Assert.False(second);
        Assert.Single(await ListAll(new QuarantineQuery(), guard.Token));
        Assert.Null(await Read("q-2", guard.Token));
    }

    /// <summary>Two consumers that both refuse one message each keep their own record, and so do two tenants.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_dedupe_is_per_consumer_and_per_tenant()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-1"), guard.Token);

        var otherConsumer = await AddAndCommit(Entry(id: "q-2", consumer: "billing"), guard.Token);
        var otherTenant = await AddAndCommit(Entry(id: "q-3", tenant: "acme"), guard.Token);

        Assert.True(otherConsumer);
        Assert.True(otherTenant);
    }

    /// <summary>Entries with no message ID cannot be told apart, so each is kept.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_entries_without_a_message_id_are_all_kept()
    {
        using var guard = new CancellationTokenSource(Guard);

        Assert.True(await AddAndCommit(Entry(id: "q-1", messageId: null), guard.Token));
        Assert.True(await AddAndCommit(Entry(id: "q-2", messageId: null), guard.Token));

        Assert.Equal(2, (await ListAll(new QuarantineQuery(), guard.Token)).Length);
    }

    /// <summary>An active record becomes replayed once; a second resolve changes nothing.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_resolve_moves_an_active_record_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(), guard.Token);
        Time.Advance(TimeSpan.FromMinutes(5));

        bool first;
        bool second;
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            first = await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Replayed, "operator", null, guard.Token);
            second = await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "operator", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var record = await Read("q-1", guard.Token);
        Assert.True(first);
        Assert.False(second);
        Assert.Equal(QuarantineStatus.Replayed, record?.Status);
        Assert.Equal(Time.GetUtcNow(), record?.ResolvedAt);
    }

    /// <summary>A resolved record keeps who resolved it, how and when, and the note the caller gave: the audit trail.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_resolve_records_who_how_and_when()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-1", messageId: "m-1"), guard.Token);
        await AddAndCommit(Entry(id: "q-2", messageId: "m-2"), guard.Token);
        Time.Advance(TimeSpan.FromMinutes(5));

        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "alice@ops", "duplicate of the March import", guard.Token);
            await Quarantine(tx).ResolveQuarantineAsync("q-2", QuarantineStatus.Replayed, "bob@ops", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var discarded = await Read("q-1", guard.Token);
        var replayed = await Read("q-2", guard.Token);
        Assert.Equal((QuarantineStatus.Discarded, Time.GetUtcNow(), "alice@ops", "duplicate of the March import"), (discarded?.Status, discarded?.ResolvedAt, discarded?.ResolvedBy, discarded?.ResolutionNote));
        Assert.Equal((QuarantineStatus.Replayed, "bob@ops", (string?)null), (replayed?.Status, replayed?.ResolvedBy, replayed?.ResolutionNote));
    }

    /// <summary>A second resolve does not overwrite who resolved the record first.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_second_resolve_keeps_the_first_actor()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Replayed, "alice", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            Assert.False(await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "mallory", "late", guard.Token));
            await tx.CommitAsync(guard.Token);
        }

        var record = await Read("q-1", guard.Token);
        Assert.Equal(("alice", QuarantineStatus.Replayed), (record?.ResolvedBy, record?.Status));
    }

    /// <summary>An active record has no resolver, and a resolve without an actor is refused: an audit record with no who is not one.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_active_record_has_no_resolver_and_a_resolve_needs_an_actor()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(), guard.Token);

        var record = await Read("q-1", guard.Token);

        Assert.Null(record?.ResolvedBy);
        Assert.Null(record?.ResolutionNote);
        await using var tx = await Store.BeginTransactionAsync(guard.Token);
        await Assert.ThrowsAsync<ArgumentException>(async () => await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "", null, guard.Token));
    }

    /// <summary>Resolving an unknown ID is false, and resolving to Active is refused.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_resolve_of_an_unknown_id_is_false_and_resolving_to_active_is_refused()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using var tx = await Store.BeginTransactionAsync(guard.Token);

        Assert.False(await Quarantine(tx).ResolveQuarantineAsync("nope", QuarantineStatus.Discarded, "operator", null, guard.Token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await Quarantine(tx).ResolveQuarantineAsync("nope", QuarantineStatus.Active, "operator", null, guard.Token));
    }

    /// <summary>A rolled back resolve leaves the record active.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_resolve_in_a_rolled_back_transaction_leaves_the_record_active()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "operator", null, guard.Token);
        }

        Assert.Equal(QuarantineStatus.Active, (await Read("q-1", guard.Token))?.Status);
    }

    /// <summary>
    /// While one transaction has resolved a record and not yet committed, a resolve of that record in another transaction does not succeed:
    /// a database store makes it wait and then finds the record resolved. Quarantine replay depends on this to hold its record while the
    /// handler runs.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_resolve_held_by_an_open_transaction_keeps_a_concurrent_resolve_from_succeeding()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(), guard.Token);
        await using var first = await Store.BeginTransactionAsync(guard.Token);
        Assert.True(await Quarantine(first).ResolveQuarantineAsync("q-1", QuarantineStatus.Replayed, "replayer", null, guard.Token));

        await using var second = await Store.BeginTransactionAsync(guard.Token);
        var competing = Quarantine(second).ResolveQuarantineAsync("q-1", QuarantineStatus.Discarded, "discarder", null, guard.Token).AsTask();
        await first.CommitAsync(guard.Token);

        Assert.False(await competing);
        await second.CommitAsync(guard.Token);
        var record = await Read("q-1", guard.Token);
        Assert.Equal(QuarantineStatus.Replayed, record?.Status);
        Assert.Equal("replayer", record?.ResolvedBy);
    }

    /// <summary>Once a message's record is resolved, the same message can be quarantined again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_message_can_be_quarantined_again_after_its_record_is_resolved()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-1"), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-1", QuarantineStatus.Replayed, "operator", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        Assert.True(await AddAndCommit(Entry(id: "q-2"), guard.Token));
    }

    /// <summary>A listing that leaves out the envelope and payload returns every other field, and empty envelopes and payloads.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_list_without_envelope_and_payload_returns_the_rest_of_each_record()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Entry();
        await AddAndCommit(entry, guard.Token);

        var listed = Assert.Single(await ListAll(new QuarantineQuery { IncludeEnvelopeAndPayload = false }, guard.Token));

        Assert.True(listed.Entry.Envelope.IsEmpty);
        Assert.True(listed.Entry.Payload.IsEmpty);
        Assert.Equal(
            (entry.QuarantineId, entry.Tenant, entry.Consumer, entry.MessageId, entry.Reason, entry.Description, entry.DeliveryCount),
            (listed.Entry.QuarantineId, listed.Entry.Tenant, listed.Entry.Consumer, listed.Entry.MessageId, listed.Entry.Reason, listed.Entry.Description, listed.Entry.DeliveryCount));
        Assert.Equal(entry.Payload.ToArray(), Assert.Single(await ListAll(new QuarantineQuery(), guard.Token)).Entry.Payload.ToArray());
    }

    /// <summary>List returns oldest first, filters by consumer, reason and status, and honours the limit.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_list_filters_orders_oldest_first_and_limits()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-1", messageId: "m-1"), guard.Token);
        Time.Advance(TimeSpan.FromSeconds(1));
        await AddAndCommit(Entry(id: "q-2", messageId: "m-2", consumer: "billing", reason: "RetriesExhausted"), guard.Token);
        Time.Advance(TimeSpan.FromSeconds(1));
        await AddAndCommit(Entry(id: "q-3", messageId: "m-3"), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Quarantine(tx).ResolveQuarantineAsync("q-3", QuarantineStatus.Discarded, "operator", null, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var active = await ListAll(new QuarantineQuery(), guard.Token);
        var everything = await ListAll(new QuarantineQuery { Status = null }, guard.Token);
        var billing = await ListAll(new QuarantineQuery { Consumer = "billing" }, guard.Token);
        var exhausted = await ListAll(new QuarantineQuery { Reason = "RetriesExhausted" }, guard.Token);
        var discarded = await ListAll(new QuarantineQuery { Status = QuarantineStatus.Discarded }, guard.Token);
        var limited = await ListAll(new QuarantineQuery { Status = null, MaxRecords = 2 }, guard.Token);

        Assert.Equal(["q-1", "q-2"], active.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-1", "q-2", "q-3"], everything.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-2"], billing.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-2"], exhausted.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-3"], discarded.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-1", "q-2"], limited.Select(r => r.Entry.QuarantineId));
    }

    /// <summary>A tenant filter lists only that tenant's records; the empty string selects records without a tenant; no filter lists all.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_list_filters_by_tenant()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddAndCommit(Entry(id: "q-acme", messageId: "m-1", tenant: "acme"), guard.Token);
        Time.Advance(TimeSpan.FromSeconds(1));
        await AddAndCommit(Entry(id: "q-globex", messageId: "m-1", tenant: "globex"), guard.Token);
        Time.Advance(TimeSpan.FromSeconds(1));
        await AddAndCommit(Entry(id: "q-none", messageId: "m-1", tenant: null), guard.Token);

        var all = await ListAll(new QuarantineQuery(), guard.Token);
        var acme = await ListAll(new QuarantineQuery { Tenant = "acme" }, guard.Token);
        var untenanted = await ListAll(new QuarantineQuery { Tenant = string.Empty }, guard.Token);
        var unknown = await ListAll(new QuarantineQuery { Tenant = "initech" }, guard.Token);

        Assert.Equal(["q-acme", "q-globex", "q-none"], all.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-acme"], acme.Select(r => r.Entry.QuarantineId));
        Assert.Equal(["q-none"], untenanted.Select(r => r.Entry.QuarantineId));
        Assert.Empty(unknown);
    }

    /// <summary>Reading an unknown ID is null.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Quarantine_get_of_an_unknown_id_is_null()
    {
        using var guard = new CancellationTokenSource(Guard);

        Assert.Null(await Read("nope", guard.Token));
    }
}
