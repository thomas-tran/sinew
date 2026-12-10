using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

public sealed record Ping(string Text);

[JsonSerializable(typeof(Ping))]
internal sealed partial class PingJson : JsonSerializerContext;

/// <summary>A transport that can fail a send before it reaches the inner transport.</summary>
internal sealed class FlakyTransport(ITransport inner) : ITransport
{
    public Func<Exception?>? BeforeSend { get; set; }

    /// <summary>Runs after the inner transport accepted the batch and before the send returns: the moment a relay can still lose its lease.</summary>
    public Func<ValueTask>? AfterSend { get; set; }

    public string Name => inner.Name;

    public TransportCapabilities Capabilities => inner.Capabilities;

    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) =>
        new Sender(await inner.CreateSenderAsync(route, ct), this);

    public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
        inner.CreateReceiverAsync(subscription, sink, ct);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private sealed class Sender(ITransportSender inner, FlakyTransport owner) : ITransportSender
    {
        public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
        {
            if (owner.BeforeSend?.Invoke() is { } failure)
            {
                throw failure;
            }

            await inner.SendBatchAsync(batch, ct);
            if (owner.AfterSend is { } after)
            {
                await after();
            }
        }
    }
}

/// <summary>A store that fails the next mark-sent call, as a relay process that dies after the broker accepted the batch.</summary>
internal sealed class MarkCrashStore(IMessageStore inner) : IMessageStore
{
    public bool CrashOnNextMark { get; set; }

    public ILeaseStore Leases => inner.Leases;

    public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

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

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
        inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct) =>
        inner.ReleaseOutboxAsync(rows, fence, failure, ct);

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

/// <summary>Counts finished deliveries of an inner sink.</summary>
internal sealed class CountingSink(IMessageSink inner) : IMessageSink
{
    private int _finished;

    public int Finished => Volatile.Read(ref _finished);

    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        try
        {
            return await inner.OnMessageAsync(envelope, ct);
        }
        finally
        {
            Interlocked.Increment(ref _finished);
        }
    }
}

/// <summary>Records the IDs of delivered messages.</summary>
internal sealed class IdSink : IMessageSink
{
    private readonly ConcurrentQueue<string> _ids = new();

    public IReadOnlyList<string> Ids => _ids.ToArray();

    public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        if (CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _))
        {
            _ids.Enqueue(header.Id);
        }

        return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
    }
}

/// <summary>PostgreSQL behaviour the conformance kit cannot see: schema script, SKIP LOCKED, crash and resume, failure injection, joined transactions.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStoreTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
    private readonly string _schema = PostgresFixture.NewSchema();
    private readonly List<IAsyncDisposable> _disposables = [];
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
    public async Task Schema_script_is_idempotent_and_safe_to_run_from_several_instances_at_once()
    {
        var schema = PostgresFixture.NewSchema();
        var ct = TestContext.Current.CancellationToken;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => PostgreSqlSchema.EnsureAsync(_dataSource, schema, _time, ct), ct)));
        await PostgreSqlSchema.EnsureAsync(_dataSource, schema, _time, ct);

        await using var command = _dataSource.CreateCommand($"SELECT version FROM \"{schema}\".schema_version WHERE component = 'messaging'");
        Assert.Equal(PostgreSqlSchema.CurrentVersion, await command.ExecuteScalarAsync(ct));
        await using var count = _dataSource.CreateCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = @s");
        count.Parameters.AddWithValue("s", schema);
        // Eight tables: the five of the outbox, inbox, sagas and leases, plus receipt, recurring and quarantine.
        Assert.Equal(8L, await count.ExecuteScalarAsync(ct));
    }

    [Theory]
    [InlineData("sinew\"; DROP TABLE x; --")]
    [InlineData("1abc")]
    [InlineData("has space")]
    [InlineData("")]
    public void Schema_names_that_are_not_plain_identifiers_are_refused(string schema)
    {
        Assert.Throws<ArgumentException>(() => PostgreSqlSchema.Quote(schema));
    }

    [Fact]
    public async Task Claim_skips_rows_another_transaction_has_locked_instead_of_waiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await StageAsync(store, 3);
        await using var blocker = await _dataSource.OpenConnectionAsync(ct);
        await using var blockerTx = await blocker.BeginTransactionAsync(ct);
        await using (var lockRow = new NpgsqlCommand($"SELECT sequence FROM \"{_schema}\".outbox ORDER BY sequence LIMIT 1 FOR UPDATE", blocker, blockerTx))
        {
            await lockRow.ExecuteScalarAsync(ct);
        }

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        guard.CancelAfter(TimeSpan.FromSeconds(20));
        var claimed = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 10, TimeSpan.FromMinutes(1)), guard.Token);

        Assert.Equal(2, claimed.Count);
        await blockerTx.CommitAsync(ct);
        var rest = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 10, TimeSpan.FromMinutes(1)), ct);
        Assert.Single(rest);
    }

    [Fact]
    public async Task Concurrent_claimers_split_the_rows_without_overlap()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await StageAsync(store, 200);
        var claimed = new ConcurrentBag<string>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            while (true)
            {
                var batch = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay-" + worker, 1, 7, TimeSpan.FromMinutes(1)), ct);
                if (batch.Count == 0)
                {
                    return;
                }

                foreach (var row in batch)
                {
                    claimed.Add(row.Message.MessageId);
                }
            }
        }, ct)));

        Assert.Equal(200, claimed.Count);
        Assert.Equal(200, claimed.Distinct().Count());
    }

    [Fact]
    public async Task Relay_that_dies_after_sending_is_replaced_by_one_on_a_new_connection_that_resends_the_same_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstStore = new MarkCrashStore(CreateStore());
        var ids = await StageAsync(firstStore, 5);
        var sink = new IdSink();
        await ListenAsync(sink);
        var crashed = Relay(firstStore, _broker, "relay-a");
        firstStore.CrashOnNextMark = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await crashed.RunOnceAsync(ct));
        await WaitUntilAsync(() => sink.Ids.Count == 5);

        // The first process is gone. A second one connects through its own data source and finds the rows still claimed.
        await using var secondSource = postgres.CreateDataSource();
        var secondStore = new PostgreSqlMessageStore(secondSource, _time, new PostgreSqlStoreOptions { Schema = _schema });
        var survivor = Relay(secondStore, _broker, "relay-b");
        var whileLeased = await survivor.RunOnceAsync(ct);
        _time.Advance(TimeSpan.FromSeconds(31));
        var afterExpiry = await survivor.RunOnceAsync(ct);
        await WaitUntilAsync(() => sink.Ids.Count == 10);

        Assert.Equal(0, whileLeased.Sent);
        Assert.Equal(5, afterExpiry.Sent);
        Assert.Equal(ids.Order(), sink.Ids.Distinct().Order());
        Assert.Equal(5, sink.Ids.Distinct().Count());
        Assert.Equal(0, await CountAsync("status = 0"));
    }

    [Fact]
    public async Task Relay_when_the_transport_throws_keeps_the_row_counts_attempts_and_sends_it_once_the_broker_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var id = Assert.Single(await StageAsync(store, 1));
        var sink = new IdSink();
        await ListenAsync(sink);
        var transport = new FlakyTransport(_broker);
        var failures = 2;
        transport.BeforeSend = () => failures-- > 0 ? new InvalidOperationException("broker down") : null;
        var relay = Relay(store, transport, "relay-a", o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(1);
            o.Jitter = () => 1.0;
        });

        var first = await relay.RunOnceAsync(ct);
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = await relay.RunOnceAsync(ct);
        _time.Advance(TimeSpan.FromSeconds(2));
        var third = await relay.RunOnceAsync(ct);
        await WaitUntilAsync(() => sink.Ids.Count == 1);

        Assert.Equal(1, first.Released);
        Assert.Equal(1, second.Released);
        Assert.Equal(1, third.Sent);
        Assert.Equal(new[] { id }, sink.Ids);
        await using var command = _dataSource.CreateCommand($"SELECT attempts, last_error, status FROM \"{_schema}\".outbox");
        var reader = await command.ExecuteReaderAsync(ct);
        await using (reader)
        {
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(2, reader.GetInt32(0));
            Assert.Equal("InvalidOperationException", reader.GetString(1));
            Assert.Equal(1, reader.GetInt16(2));
        }
    }

    [Fact]
    public async Task Two_relays_on_separate_connections_send_every_row_exactly_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await using var otherSource = postgres.CreateDataSource();
        var otherStore = new PostgreSqlMessageStore(otherSource, _time, new PostgreSqlStoreOptions { Schema = _schema });
        var ids = await StageAsync(store, 80);
        var sink = new IdSink();
        await ListenAsync(sink);
        var relays = new[] { Relay(store, _broker, "relay-a", o => o.BatchSize = 9), Relay(otherStore, _broker, "relay-b", o => o.BatchSize = 9) };

        var sent = await Task.WhenAll(relays.Select(relay => Task.Run(async () =>
        {
            var total = 0;
            for (var i = 0; i < 20; i++)
            {
                total += (await relay.RunOnceAsync(ct)).Sent;
            }

            return total;
        }, ct)));
        await WaitUntilAsync(() => sink.Ids.Count >= 80);

        Assert.Equal(80, sent.Sum());
        Assert.Equal(ids.Order(), sink.Ids.Order());
    }

    [Fact]
    public async Task Staging_through_a_joined_transaction_commits_and_rolls_back_with_the_business_data()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = CreateStore();
        await using (var create = _dataSource.CreateCommand($"CREATE TABLE \"{_schema}\".orders (id uuid PRIMARY KEY)"))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        var rolledBack = Guid.NewGuid();
        var committed = Guid.NewGuid();
        foreach (var (orderId, commit) in new[] { (rolledBack, false), (committed, true) })
        {
            await using var connection = await _dataSource.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using (var insert = new NpgsqlCommand($"INSERT INTO \"{_schema}\".orders (id) VALUES (@id)", connection, transaction))
            {
                insert.Parameters.AddWithValue("id", orderId);
                await insert.ExecuteNonQueryAsync(ct);
            }

            var joined = store.Join(connection, transaction);
            await _stager.StageAsync(joined, new Ping(orderId.ToString()), null, ct);
            if (commit)
            {
                await transaction.CommitAsync(ct);
            }
        }

        await using var orders = _dataSource.CreateCommand($"SELECT count(*) FROM \"{_schema}\".orders");
        Assert.Equal(1L, await orders.ExecuteScalarAsync(ct));
        Assert.Equal(1, await CountAsync("true"));
    }

    [Fact]
    public async Task Consumer_on_the_postgresql_inbox_handles_a_message_once_when_the_relay_resends_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstStore = new MarkCrashStore(CreateStore());
        await StageAsync(firstStore, 1);
        var handled = 0;
        var consumer = new MessageConsumer(firstStore, _serializer, _stager, _time, new MessageConsumerOptions { Name = "pings" })
            .Handle<Ping>((_, _, _) =>
            {
                Interlocked.Increment(ref handled);
                return default;
            });
        var counting = new CountingSink(consumer);
        await ListenAsync(counting);
        var crashed = Relay(firstStore, _broker, "relay-a");
        firstStore.CrashOnNextMark = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await crashed.RunOnceAsync(ct));
        _time.Advance(TimeSpan.FromSeconds(31));
        await Relay(firstStore, _broker, "relay-b").RunOnceAsync(ct);

        await WaitUntilAsync(() => counting.Finished == 2);

        Assert.Equal(1, handled);
    }

    private PostgreSqlMessageStore CreateStore() =>
        new(_dataSource, _time, new PostgreSqlStoreOptions { Schema = _schema });

    private OutboxRelay Relay(IMessageStore store, ITransport transport, string instance, Action<RelayOptions>? configure = null)
    {
        var options = new RelayOptions { Instance = instance, LeaseTtl = TimeSpan.FromSeconds(30) };
        configure?.Invoke(options);
        return new OutboxRelay(store, transport, _time, options);
    }

    private async Task<List<string>> StageAsync(IMessageStore store, int count)
    {
        var ids = new List<string>();
        await using var tx = await store.BeginTransactionAsync(CancellationToken.None);
        for (var i = 0; i < count; i++)
        {
            ids.Add(await _stager.StageAsync(tx, new Ping("message " + i), null, CancellationToken.None));
        }

        await tx.CommitAsync(CancellationToken.None);
        return ids;
    }

    private async Task ListenAsync(IMessageSink sink)
    {
        var receiver = await _broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "test", Source = "pings", MaxInFlight = 4 }, sink, CancellationToken.None);
        _disposables.Add(receiver);
        await receiver.StartAsync(CancellationToken.None);
    }

    private async Task<long> CountAsync(string where)
    {
        await using var command = _dataSource.CreateCommand($"SELECT count(*) FROM \"{_schema}\".outbox WHERE {where}");
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, guard.Token);
        }
    }
}
