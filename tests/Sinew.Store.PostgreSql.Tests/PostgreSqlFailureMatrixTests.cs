using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// Rows of the failure matrix (docs/guide/operations/failure-behaviour.md) where a real database matters: a connection that dies
/// inside a transaction, a consumer that commits and never settles, and hosts whose clocks disagree. The in-memory store cannot
/// show these, because its "rollback" and its single clock are not the database's.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlFailureMatrixTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _schema = PostgresFixture.NewSchema();
    private readonly List<IAsyncDisposable> _disposables = [];
    private readonly FakeTimeProvider _time = new(Start);
    private NpgsqlDataSource _dataSource = null!;
    private MessageSerializer _serializer = null!;
    private MessageStager _stager = null!;
    private InMemoryTransport _broker = null!;

    public async ValueTask InitializeAsync()
    {
        _dataSource = postgres.CreateDataSource();
        await PostgreSqlSchema.EnsureAsync(_dataSource, _schema, _time);
        var contracts = new ContractRegistryBuilder().Add("test.ping", 1, PingJson.Default.Ping, destination: "pings").Build();
        _serializer = new MessageSerializer(contracts, _time, new MessageSerializerOptions { ServiceName = "tests" });
        _stager = new MessageStager(_serializer);
        _broker = new InMemoryTransport("memory", _time);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables)
        {
            await disposable.DisposeAsync();
        }

        await _broker.DisposeAsync();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task Crash_between_the_handler_commit_and_settlement_is_a_duplicate_for_a_consumer_on_a_new_connection()
    {
        var firstConsumer = CreateConsumer(CreateStore(_dataSource, _time), out var handled);
        var message = _serializer.Serialize(new Ping("hello"));
        var firstDecision = await firstConsumer.OnMessageAsync(Envelope(message), Ct);

        // The consumer process is gone before the broker heard about the commit. Its replacement has its own connection pool.
        await using var otherSource = postgres.CreateDataSource();
        var secondConsumer = CreateConsumer(CreateStore(otherSource, _time), out var handledAgain);
        var secondDecision = await secondConsumer.OnMessageAsync(Envelope(message, deliveryCount: 2), Ct);

        Assert.Equal(SettlementKind.Complete, firstDecision.Kind);
        Assert.Equal(SettlementKind.Complete, secondDecision.Kind);
        Assert.Equal(1, handled.Count + handledAgain.Count);
        Assert.Equal(1, await CountAsync("outbox", "true"));
        Assert.Equal(1, await CountAsync("inbox", "true"));
    }

    [Fact]
    public async Task A_handler_that_dies_after_staging_leaves_no_inbox_record_and_no_outbox_row_and_the_redelivery_commits_once()
    {
        var store = CreateStore(_dataSource, _time);
        var attempts = 0;
        var consumer = new MessageConsumer(store, _serializer, _stager, _time, new MessageConsumerOptions { Name = "pings" })
            .Handle<Ping>(async (m, context, ct) =>
            {
                await context.StageAsync(new Ping("follow-up of " + m.Text), null, ct);
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("the process dies after staging, before commit");
                }
            });
        var message = _serializer.Serialize(new Ping("hello"));

        var first = await consumer.OnMessageAsync(Envelope(message), Ct);
        var rowsAfterFailure = (Outbox: await CountAsync("outbox", "true"), Inbox: await CountAsync("inbox", "true"));
        var second = await consumer.OnMessageAsync(Envelope(message, deliveryCount: 2), Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal((0L, 0L), rowsAfterFailure);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, await CountAsync("outbox", "true"));
        Assert.Equal(1, await CountAsync("inbox", "true"));
    }

    [Fact]
    public async Task A_connection_that_dies_during_staging_fails_the_publish_and_rolls_back_the_business_row_and_the_event()
    {
        await using (var create = _dataSource.CreateCommand($"CREATE TABLE \"{_schema}\".orders (id uuid PRIMARY KEY)"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        var store = CreateStore(_dataSource, _time);
        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var insert = new NpgsqlCommand($"INSERT INTO \"{_schema}\".orders (id) VALUES (@id)", connection, transaction))
            {
                insert.Parameters.AddWithValue("id", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync(Ct);
            }

            await using (var kill = _dataSource.CreateCommand("SELECT pg_terminate_backend(@pid)"))
            {
                kill.Parameters.AddWithValue("pid", connection.ProcessID);
                Assert.True((bool)(await kill.ExecuteScalarAsync(Ct))!);
            }

            var joined = store.Join(connection, transaction);
            await Assert.ThrowsAnyAsync<Exception>(async () => await _stager.StageAsync(joined, new Ping("order placed"), null, Ct));
        }

        Assert.Equal(0, await CountAsync("outbox", "true"));
        await using var orders = _dataSource.CreateCommand($"SELECT count(*) FROM \"{_schema}\".orders");
        Assert.Equal(0L, await orders.ExecuteScalarAsync(Ct));

        // The pool drops the dead connection: the next publish needs nothing from the operator.
        await using var tx = await store.BeginTransactionAsync(Ct);
        await _stager.StageAsync(tx, new Ping("after the outage"), null, Ct);
        await tx.CommitAsync(Ct);
        Assert.Equal(1, await CountAsync("outbox", "true"));
    }

    [Fact]
    public async Task A_relay_whose_clock_runs_ahead_sends_a_scheduled_message_early_by_the_skew()
    {
        var skew = TimeSpan.FromMinutes(3);
        var due = Start + TimeSpan.FromMinutes(10);
        var producer = CreateStore(_dataSource, _time);
        await StageDueAsync(producer, due);
        var aheadClock = new FakeTimeProvider(Start + skew);
        var ahead = Relay(CreateStore(_dataSource, aheadClock), aheadClock, "relay-ahead");
        var sink = await ListenAsync();

        var beforeDue = await ahead.RunOnceAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(7));
        aheadClock.Advance(TimeSpan.FromMinutes(7));
        var early = await ahead.RunOnceAsync(Ct);
        await sink.NextAsync();

        // By the producer's clock the message was due in three minutes; nothing holds it back, because due times are compared on the relay's clock.
        Assert.Equal(0, beforeDue.Sent);
        Assert.Equal(1, early.Sent);
        Assert.Equal(skew, due - _time.GetUtcNow());
    }

    [Fact]
    public async Task A_relay_whose_clock_runs_behind_sends_a_scheduled_message_late_by_the_skew_and_does_not_lose_it()
    {
        var skew = TimeSpan.FromMinutes(3);
        var due = Start + TimeSpan.FromMinutes(10);
        var producer = CreateStore(_dataSource, _time);
        await StageDueAsync(producer, due);
        var behindClock = new FakeTimeProvider(Start - skew);
        var behind = Relay(CreateStore(_dataSource, behindClock), behindClock, "relay-behind");
        var sink = await ListenAsync();

        _time.Advance(TimeSpan.FromMinutes(10));
        behindClock.Advance(TimeSpan.FromMinutes(10));
        var late = await behind.RunOnceAsync(Ct);
        behindClock.Advance(skew);
        var caughtUp = await behind.RunOnceAsync(Ct);
        await sink.NextAsync();

        Assert.Equal(0, late.Sent);
        Assert.Equal(1, caughtUp.Sent);
        Assert.Equal(due, _time.GetUtcNow());
    }

    [Fact]
    public async Task A_relay_whose_clock_runs_ahead_by_more_than_the_lease_takes_a_live_lease_and_the_message_is_sent_twice_but_handled_once()
    {
        var leaseTtl = TimeSpan.FromSeconds(30);
        var storeA = CreateStore(_dataSource, _time);
        var ids = await StageAsync(storeA, 1);
        var skewedClock = new FakeTimeProvider(Start + leaseTtl + leaseTtl);
        var relayB = Relay(CreateStore(_dataSource, skewedClock), skewedClock, "relay-b", leaseTtl);
        var handled = 0;
        var consumer = CreateConsumer(storeA, out _, () => Interlocked.Increment(ref handled), stageFollowUp: false);
        var sink = new SignalSink(consumer);
        await ListenAsync(sink);
        RelayCycleResult resultB = default;
        var transportA = new FlakyTransport(_broker);

        // Relay A is healthy and holds the lease on its own clock. Between its send and its mark, B's clock says the lease ran out.
        transportA.AfterSend = async () => resultB = await relayB.RunOnceAsync(Ct);
        var relayA = Relay(storeA, _time, "relay-a", leaseTtl, transportA);
        var resultA = await relayA.RunOnceAsync(Ct);
        await sink.NextAsync();
        await sink.NextAsync();

        Assert.Equal(1, resultB.Sent);
        Assert.Equal(0, resultA.Sent);
        Assert.Equal(1, resultA.LeasesLost);
        Assert.Equal(2, sink.Ids.Count);
        Assert.Equal(ids, sink.Ids.Distinct());
        Assert.Equal(1, handled);
        Assert.Equal(0, await CountAsync("outbox", "status = 0"));
    }

    private PostgreSqlMessageStore CreateStore(NpgsqlDataSource source, TimeProvider time) =>
        new(source, time, new PostgreSqlStoreOptions { Schema = _schema });

    private OutboxRelay Relay(IMessageStore store, TimeProvider time, string instance, TimeSpan? leaseTtl = null, ITransport? transport = null) =>
        new(store, transport ?? _broker, time, new RelayOptions { Instance = instance, LeaseTtl = leaseTtl ?? TimeSpan.FromSeconds(30) });

    // The follow-up gives the handler an effect that commits with the inbox record. It is off where the relay would carry it back to this same consumer.
    private MessageConsumer CreateConsumer(IMessageStore store, out List<string> handled, Action? onHandled = null, bool stageFollowUp = true)
    {
        var seen = new List<string>();
        handled = seen;
        return new MessageConsumer(store, _serializer, _stager, _time, new MessageConsumerOptions { Name = "pings" })
            .Handle<Ping>(async (m, context, ct) =>
            {
                seen.Add(m.Text);
                onHandled?.Invoke();
                if (stageFollowUp)
                {
                    await context.StageAsync(new Ping("follow-up of " + m.Text), null, ct);
                }
            });
    }

    private static IncomingEnvelope Envelope(SerializedMessage message, int deliveryCount = 1) => new()
    {
        Headers = CloudEventsHeaders.Write(message.Header),
        Payload = message.Payload,
        DeliveryCount = deliveryCount,
        Received = new NoSettlement(),
    };

    private async Task StageDueAsync(PostgreSqlMessageStore store, DateTimeOffset due)
    {
        await using var tx = await store.BeginTransactionAsync(Ct);
        await _stager.StageAsync(tx, new Ping("scheduled"), new StageOptions { DeliverAt = due }, Ct);
        await tx.CommitAsync(Ct);
    }

    private async Task<List<string>> StageAsync(PostgreSqlMessageStore store, int count)
    {
        var ids = new List<string>();
        await using var tx = await store.BeginTransactionAsync(Ct);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await _stager.StageAsync(tx, new Ping("message " + i), null, Ct));
        }

        await tx.CommitAsync(Ct);
        return ids;
    }

    private async Task<SignalSink> ListenAsync()
    {
        var sink = new SignalSink(null);
        await ListenAsync(sink);
        return sink;
    }

    private async Task ListenAsync(IMessageSink sink)
    {
        var receiver = await _broker.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "test", Source = "pings", MaxInFlight = 4 }, sink, Ct);
        _disposables.Add(receiver);
        await receiver.StartAsync(Ct);
    }

    private async Task<long> CountAsync(string table, string where)
    {
        await using var command = _dataSource.CreateCommand($"SELECT count(*) FROM \"{_schema}\".{table} WHERE {where}");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class NoSettlement : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    /// <summary>Records each delivery's message ID and signals it, then lets an optional consumer decide.</summary>
    private sealed class SignalSink(IMessageSink? consumer) : IMessageSink
    {
        private readonly Channel<string> _signal = Channel.CreateUnbounded<string>();
        private readonly List<string> _ids = [];

        public IReadOnlyList<string> Ids
        {
            get
            {
                lock (_ids)
                {
                    return [.. _ids];
                }
            }
        }

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = consumer is null ? SettlementDecision.Complete : await consumer.OnMessageAsync(envelope, ct);
            if (CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _))
            {
                lock (_ids)
                {
                    _ids.Add(header.Id);
                }
            }

            _signal.Writer.TryWrite(string.Empty);
            return decision;
        }

        public async Task NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _signal.Reader.ReadAsync(guard.Token);
        }
    }
}
