using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests;

/// <summary>An <see cref="IMeterFactory"/> whose meters are scoped to this instance, so parallel tests do not see each other's measurements.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly ConcurrentBag<Meter> _meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, this);
        _meters.Add(meter);
        return meter;
    }

    public void Dispose()
    {
        foreach (var meter in _meters)
        {
            meter.Dispose();
        }
    }
}

/// <summary>Collects counter and histogram measurements of one <see cref="TestMeterFactory"/>.</summary>
internal sealed class Measurements : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentBag<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> _all = [];
    private readonly ConcurrentBag<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> _histograms = [];

    // Set only while Observe collects an observable gauge, which reports through the same callback as a counter.
    private List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>? _observed;

    private List<(string Name, double Value)>? _observedDoubles;

    public Measurements(TestMeterFactory factory)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            _all.Add((instrument.Name, value, tags.ToArray()));
            _observed?.Add((instrument.Name, value, tags.ToArray()));
        });
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            _histograms.Add((instrument.Name, value, tags.ToArray()));
            _observedDoubles?.Add((instrument.Name, value));
        });
        _listener.Start();
    }

    /// <summary>The value an observable gauge of longs reports right now for the series with the tag, or null when it reports none.</summary>
    public long? Observe(string name, string tag, object value)
    {
        var observed = new List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>();
        _observed = observed;
        try
        {
            _listener.RecordObservableInstruments();
        }
        finally
        {
            _observed = null;
        }

        var matches = observed.Where(m => m.Name == name && m.Tags.Any(t => t.Key == tag && Equals(t.Value, value))).ToArray();
        return matches.Length == 0 ? null : matches[^1].Value;
    }

    /// <summary>The value an untagged observable gauge of longs reports right now, or null when it reports none.</summary>
    public long? ObserveAny(string name)
    {
        var observed = new List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>();
        _observed = observed;
        try
        {
            _listener.RecordObservableInstruments();
        }
        finally
        {
            _observed = null;
        }

        var matches = observed.Where(m => m.Name == name).ToArray();
        return matches.Length == 0 ? null : matches[^1].Value;
    }

    /// <summary>The value an untagged observable gauge of doubles reports right now, or null when it reports none.</summary>
    public double? ObserveAnyDouble(string name)
    {
        var observed = new List<(string Name, double Value)>();
        _observedDoubles = observed;
        try
        {
            _listener.RecordObservableInstruments();
        }
        finally
        {
            _observedDoubles = null;
        }

        var matches = observed.Where(m => m.Name == name).ToArray();
        return matches.Length == 0 ? null : matches[^1].Value;
    }

    /// <summary>Every tag of every counter and histogram measurement as <c>key=value</c> text, for tests that assert what must never become a tag.</summary>
    public IReadOnlyList<string> AllTags() =>
        [.. _all.SelectMany(m => m.Tags).Concat(_histograms.SelectMany(m => m.Tags)).Select(t => t.Key + "=" + t.Value).Distinct()];

    public long Sum(string name) => _all.Where(m => m.Name == name).Sum(m => m.Value);

    public long Sum(string name, string tag, object value) =>
        _all.Where(m => m.Name == name && m.Tags.Any(t => t.Key == tag && Equals(t.Value, value))).Sum(m => m.Value);

    /// <summary>The recorded values of a histogram of doubles, in no particular order.</summary>
    public double[] Recorded(string name) => _histograms.Where(m => m.Name == name).Select(m => m.Value).ToArray();

    public double[] Recorded(string name, string tag, object value) =>
        _histograms.Where(m => m.Name == name && m.Tags.Any(t => t.Key == tag && Equals(t.Value, value))).Select(m => m.Value).ToArray();

    /// <summary>The recorded values of a histogram of longs (batch sizes), in no particular order.</summary>
    public long[] RecordedCounts(string name) => _all.Where(m => m.Name == name).Select(m => m.Value).ToArray();

    public void Dispose() => _listener.Dispose();
}

/// <summary>A receiver on one destination that records deliveries and settles with a scripted decision.</summary>
internal sealed class CollectingSink(Func<IncomingEnvelope, SettlementDecision>? decide = null) : IMessageSink
{
    private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
    private readonly ConcurrentQueue<IncomingEnvelope> _all = new();

    public IReadOnlyList<IncomingEnvelope> Deliveries => _all.ToArray();

    public IReadOnlyList<string> Ids => _all.Select(IdOf).ToArray();

    public static string IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : string.Empty;

    public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        _all.Enqueue(envelope);
        _channel.Writer.TryWrite(envelope);
        return new ValueTask<SettlementDecision>(decide?.Invoke(envelope) ?? SettlementDecision.Complete);
    }

    public async Task<IncomingEnvelope> NextAsync()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await _channel.Reader.ReadAsync(guard.Token);
    }

    public async Task<IReadOnlyList<IncomingEnvelope>> NextAsync(int count)
    {
        var list = new List<IncomingEnvelope>();
        for (var i = 0; i < count; i++)
        {
            list.Add(await NextAsync());
        }

        return list;
    }
}

/// <summary>A transport that wraps another and lets a test inject failures or run code between send and settle.</summary>
internal sealed class FaultyTransport(ITransport inner) : ITransport
{
    public Func<ReadOnlyMemory<OutgoingEnvelope>, Exception?>? BeforeSend { get; set; }

    public Func<ReadOnlyMemory<OutgoingEnvelope>, ValueTask>? AfterSend { get; set; }

    /// <summary>Runs before the batch reaches the broker, with the send's token, so a test can hold a send open.</summary>
    public Func<ReadOnlyMemory<OutgoingEnvelope>, CancellationToken, Task>? DuringSend { get; set; }

    public string Name => inner.Name;

    public TransportCapabilities Capabilities => inner.Capabilities;

    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) =>
        new FaultySender(await inner.CreateSenderAsync(route, ct), this);

    public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
        inner.CreateReceiverAsync(subscription, sink, ct);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private sealed class FaultySender(ITransportSender inner, FaultyTransport owner) : ITransportSender
    {
        public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
        {
            if (owner.BeforeSend?.Invoke(batch) is { } failure)
            {
                throw failure;
            }

            if (owner.DuringSend is { } during)
            {
                await during(batch, ct);
            }

            await inner.SendBatchAsync(batch, ct);
            if (owner.AfterSend is { } after)
            {
                await after(batch);
            }
        }
    }
}

/// <summary>A store whose mark-sent call can be made to fail once, modelling a relay that crashes after sending and before marking.</summary>
internal sealed class CrashingStore(IMessageStore inner) : IMessageStore, IOutboxQuarantineStore
{
    /// <summary>Runs in place of moving a row to the quarantine and gets the real move, so a test can fail before or after it.</summary>
    public Func<Func<ValueTask<bool>>, ValueTask<bool>>? OnQuarantine { get; set; }

    public ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct)
    {
        ValueTask<bool> Move() => ((IOutboxQuarantineStore)inner).QuarantineOutboxAsync(row, fence, entry, ct);
        return OnQuarantine is { } script ? script(Move) : Move();
    }

    public ValueTask<OutboxReleaseOutcome> ReleaseQuarantinedOutboxAsync(string quarantineId, OutboxMessage message, string releasedBy, CancellationToken ct) =>
        ((IOutboxQuarantineStore)inner).ReleaseQuarantinedOutboxAsync(quarantineId, message, releasedBy, ct);

    public bool CrashOnNextMark { get; set; }

    /// <summary>Makes the next release of outbox rows throw, as a store that goes down after a failed send would.</summary>
    public bool FailNextRelease { get; set; }

    /// <summary>How many of the next transactions fail to begin, as a store that is down at start-up does.</summary>
    public int FailBeginTransactions { get; set; }

    /// <summary>Makes the next transaction fail at commit, after its work, as a database that drops the connection would.</summary>
    public bool FailNextCommit { get; set; }

    /// <summary>Replaces the lease store the relay sees, so a test can fail or stall lease calls.</summary>
    public ILeaseStore? LeasesOverride { get; set; }

    public ILeaseStore Leases => LeasesOverride ?? inner.Leases;

    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        if (FailBeginTransactions > 0)
        {
            FailBeginTransactions--;
            throw new System.IO.IOException("simulated store outage");
        }

        var transaction = await inner.BeginTransactionAsync(ct);
        if (!FailNextCommit)
        {
            return transaction;
        }

        // The flag stays set until a transaction actually tries to commit, so a read-only transaction before it is not the victim.
        return new FailingCommitTransaction(transaction, () => FailNextCommit = false);
    }

    public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

    public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        CrashIfAsked();
        return inner.MarkSentAsync(messageIds, fence, ct);
    }

    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        CrashIfAsked();
        return inner.MarkSentAsync(rows, fence, ct);
    }

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        FailIfAsked();
        return inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);
    }

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        FailIfAsked();
        return inner.ReleaseOutboxAsync(rows, fence, failure, ct);
    }

    private void FailIfAsked()
    {
        if (FailNextRelease)
        {
            FailNextRelease = false;
            throw new InvalidOperationException("simulated store outage while releasing rows");
        }
    }

    private void CrashIfAsked()
    {
        if (CrashOnNextMark)
        {
            CrashOnNextMark = false;
            throw new InvalidOperationException("simulated crash after send, before mark");
        }
    }

    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
}

/// <summary>One in-process shop: store, transport, serializer, stager and a controllable clock.</summary>
internal sealed class ShopHarness : IAsyncDisposable
{
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    public InMemoryMessageStore InnerStore { get; }

    public CrashingStore Store { get; }

    public InMemoryTransport Broker { get; }

    public FaultyTransport Transport { get; }

    public MessageSerializer Serializer { get; }

    public MessageStager Stager { get; }

    public TestMeterFactory Meters { get; } = new();

    public Measurements Measure { get; }

    private readonly List<IAsyncDisposable> _receivers = [];

    public ShopHarness(int shards = 1, ContractRegistry? contracts = null, IMessageKeyProvider? keys = null, WireProfiles? profiles = null)
    {
        InnerStore = new InMemoryMessageStore(Time);
        Store = new CrashingStore(InnerStore);
        Broker = new InMemoryTransport("memory", Time);
        Transport = new FaultyTransport(Broker);
        Serializer = new MessageSerializer(contracts ?? Contracts.Shop(), Time, new MessageSerializerOptions { ServiceName = "orders", KeyProvider = keys });
        Stager = new MessageStager(Serializer, new MessageStagerOptions { Shards = shards, WireProfiles = profiles });
        Measure = new Measurements(Meters);
    }

    public async Task<string> StageAsync<T>(T message, StageOptions? options = null)
        where T : notnull
    {
        await using var tx = await Store.BeginTransactionAsync(CancellationToken.None);
        var id = await Stager.StageAsync(tx, message, options, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        return id;
    }

    public OutboxRelay CreateRelay(string instance = "relay-a", Action<RelayOptions>? configure = null, ITransport? transport = null, IMessageStore? store = null)
    {
        var options = new RelayOptions { Instance = instance, Shards = Stager.Shards };
        configure?.Invoke(options);
        return new OutboxRelay(store ?? Store, transport ?? Transport, Time, options, Meters);
    }

    public async Task<CollectingSink> ListenAsync(string destination, Func<IncomingEnvelope, SettlementDecision>? decide = null, int maxInFlight = 1)
    {
        var sink = new CollectingSink(decide);
        var receiver = await Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "test", Source = destination, MaxInFlight = maxInFlight }, sink, CancellationToken.None);
        _receivers.Add(receiver);
        await receiver.StartAsync(CancellationToken.None);
        return sink;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        Measure.Dispose();
        Meters.Dispose();
        await Broker.DisposeAsync();
    }
}

/// <summary>Forwards everything to a real transaction and fails the commit, which then never reaches the store.</summary>
internal sealed class FailingCommitTransaction(IStoreTransaction inner, Action onCommitFailed) : IStoreTransaction, IRecurringTransaction, IReceiptTransaction
{
    public ValueTask StageAsync(OutboxMessage message, CancellationToken ct) => inner.StageAsync(message, ct);

    public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => inner.CancelStagedAsync(messageId, tenant, ct);

    public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct) => inner.RecordInboxAsync(entry, ct);

    public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => inner.LoadSagaAsync(key, ct);

    public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => inner.InsertSagaAsync(record, ct);

    public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct) => inner.UpdateSagaAsync(record, expectedVersion, ct);

    public ValueTask CommitAsync(CancellationToken ct)
    {
        onCommitFailed();
        throw new InvalidOperationException("simulated commit failure");
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct) =>
        ((IRecurringTransaction)inner).SyncRecurringAsync(name, schedule, firstDue, ct);

    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) =>
        ((IRecurringTransaction)inner).ListDueRecurringAsync(maxRecords, ct);

    public ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct) =>
        ((IRecurringTransaction)inner).AdvanceRecurringAsync(name, expectedVersion, nextDue, firedDue, ct);

    public ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct) =>
        ((IReceiptTransaction)inner).ClaimReceiptAsync(key, requestHash, retention, ct);

    public ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct) =>
        ((IReceiptTransaction)inner).CompleteReceiptAsync(key, result, ct);

    public ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct) =>
        ((IReceiptTransaction)inner).PurgeReceiptsAsync(maxRecords, ct);
}

/// <summary>A lease store whose release can be made to throw or to stall, as a database that goes down while a relay stops.</summary>
internal sealed class ScriptedLeaseStore(ILeaseStore inner) : ILeaseStore
{
    public Func<Lease, CancellationToken, ValueTask>? OnRelease { get; set; }

    public List<string> Released { get; } = [];

    public ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct) => inner.TryAcquireAsync(resource, owner, ttl, ct);

    public ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct) => inner.RenewAsync(lease, ttl, ct);

    public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        Released.Add(lease.Resource);
        if (OnRelease is { } script)
        {
            await script(lease, ct);
        }

        await inner.ReleaseAsync(lease, ct);
    }
}
