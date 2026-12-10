using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlacedEvent(Guid OrderId, string Sku) : IIntegrationEvent;

[JsonSerializable(typeof(OrderPlacedEvent))]
internal sealed partial class OrderEventsJson : JsonSerializerContext
{
}

/// <summary>
/// The outbox against a real PostgreSQL: the business row and the event commit in one ADO.NET transaction, the relay sends them
/// and a consumer handles them once. Crashes are modelled by dropping the relay or failing the mark-sent call, never by sleeping.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlOutboxPublishTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Fails the next mark-sent call, as a relay that crashes after the broker accepted the batch.</summary>
    private sealed class CrashAfterSendStore(IMessageStore inner) : IMessageStore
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

    private sealed class Deliveries : IMessageSink
    {
        private readonly Channel<int> _handled = Channel.CreateUnbounded<int>();
        private readonly ConcurrentQueue<string> _ids = new();

        public string[] Ids => _ids.ToArray();

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            if (CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _))
            {
                _ids.Enqueue(header.Id);
            }

            _handled.Writer.TryWrite(1);
            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }

        public async Task WaitAsync(int count)
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < count; i++)
            {
                await _handled.Reader.ReadAsync(guard.Token);
            }
        }
    }

    /// <summary>One service process: its own container, data source, relay and broker over a shared schema, as after a restart.</summary>
    private sealed class Process : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        private Process(ServiceProvider provider, NpgsqlDataSource dataSource, FakeTimeProvider time, CrashAfterSendStore crashing)
        {
            _provider = provider;
            DataSource = dataSource;
            Time = time;
            Crashing = crashing;
            _scope = provider.CreateAsyncScope();
            _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        }

        public NpgsqlDataSource DataSource { get; }

        public FakeTimeProvider Time { get; }

        public CrashAfterSendStore Crashing { get; }

        public PostgreSqlMessageStore Store => _provider.GetRequiredService<PostgreSqlMessageStore>();

        public InMemoryTransport Broker => _provider.GetRequiredService<InMemoryTransport>();

        public OutboxRelay Relay => _provider.GetRequiredService<OutboxRelay>();

        public IServiceProvider Services => _scope.ServiceProvider;

        public static async Task<Process> StartAsync(string connectionString, string schema, FakeTimeProvider? clock = null)
        {
            var time = clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
            var dataSource = NpgsqlDataSource.Create(connectionString);
            await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, Ct);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(time);
            services.AddSinew();
            services.AddSinewMessaging(m =>
            {
                m.ServiceName = "orders";
                m.UsePostgreSql(dataSource, o => o.Schema = schema);
                m.UseInMemoryTransport();
                m.AddContract(OrderEventsJson.Default.OrderPlacedEvent, destination: "orders", orderingKey: e => e.OrderId.ToString());
            });
            CrashAfterSendStore? crashing = null;
            services.AddSingleton<IMessageStore>(sp => crashing = new CrashAfterSendStore(sp.GetRequiredService<PostgreSqlMessageStore>()));
            var provider = services.BuildServiceProvider(validateScopes: true);
            _ = provider.GetRequiredService<IMessageStore>();
            return new Process(provider, dataSource, time, crashing!);
        }

        public async Task<IAsyncDisposable> SubscribeAsync(IMessageSink sink)
        {
            var receiver = await Broker.CreateReceiverAsync(
                new SubscriptionDescriptor { Subscription = "test", Source = "orders", MaxInFlight = 1 }, sink, Ct);
            await receiver.StartAsync(Ct);
            return receiver;
        }

        public MessageConsumer CreateConsumer(Func<OrderPlacedEvent, ConsumeContext, CancellationToken, ValueTask> handler) =>
            new MessageConsumer(
                    Crashing,
                    _provider.GetRequiredService<MessageSerializer>(),
                    _provider.GetRequiredService<MessageStager>(),
                    Time,
                    new MessageConsumerOptions { Name = "inventory" })
                .Handle(handler);

        /// <summary>The unit of work of a request: the business insert and the event in one ADO.NET transaction.</summary>
        public async Task PlaceOrderAsync(string schema, OrderPlacedEvent order, bool commit)
        {
            await using var connection = await DataSource.OpenConnectionAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using var insert = new NpgsqlCommand($"INSERT INTO {schema}.orders (id, sku) VALUES (@id, @sku)", connection, transaction);
            insert.Parameters.AddWithValue("id", order.OrderId);
            insert.Parameters.AddWithValue("sku", order.Sku);
            await insert.ExecuteNonQueryAsync(Ct);

            using var _ = Services.GetRequiredService<StoreTransactionAccessor>().Use(Store.Join(connection, transaction));
            await Services.GetRequiredService<IDispatcher>().PublishAsync(order, Ct);

            if (commit)
            {
                await transaction.CommitAsync(Ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
            await DataSource.DisposeAsync();
        }
    }

    private async Task<(Process Process, string Schema)> StartWithOrdersTableAsync()
    {
        var schema = PostgresFixture.NewSchema();
        var process = await Process.StartAsync(postgres.ConnectionString, schema);
        await using var command = process.DataSource.CreateCommand($"CREATE TABLE {schema}.orders (id uuid PRIMARY KEY, sku text NOT NULL)");
        await command.ExecuteNonQueryAsync(Ct);
        return (process, schema);
    }

    private static async Task<long> CountOrdersAsync(Process process, string schema)
    {
        await using var command = process.DataSource.CreateCommand($"SELECT count(*) FROM {schema}.orders");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task Publish_in_a_joined_transaction_commits_with_the_business_row_and_a_consumer_handles_it()
    {
        var (process, schema) = await StartWithOrdersTableAsync();
        await using var _ = process;
        var handled = new List<OrderPlacedEvent>();
        var sink = new Deliveries();
        var consumer = process.CreateConsumer((evt, _, _) =>
        {
            handled.Add(evt);
            return default;
        });
        await using var receiver = await process.SubscribeAsync(new ForwardingSink(consumer, sink));
        var order = new OrderPlacedEvent(Guid.NewGuid(), "SKU-1");

        await process.PlaceOrderAsync(schema, order, commit: true);
        var result = await process.Relay.RunOnceAsync(Ct);
        await sink.WaitAsync(1);

        Assert.Equal(1, result.Sent);
        Assert.Equal(1, await CountOrdersAsync(process, schema));
        Assert.Equal(order, Assert.Single(handled));
    }

    [Fact]
    public async Task Rollback_of_the_business_transaction_leaves_no_order_and_stages_no_event()
    {
        var (process, schema) = await StartWithOrdersTableAsync();
        await using var _ = process;

        await process.PlaceOrderAsync(schema, new OrderPlacedEvent(Guid.NewGuid(), "SKU-1"), commit: false);
        var result = await process.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, await CountOrdersAsync(process, schema));
        Assert.Equal(0, result.Sent);
        var claimable = await process.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 10, TimeSpan.FromMinutes(1)), Ct);
        Assert.Empty(claimable);
    }

    [Fact]
    public async Task Crash_between_commit_and_send_loses_nothing_a_restarted_process_sends_the_event()
    {
        var (first, schema) = await StartWithOrdersTableAsync();
        var order = new OrderPlacedEvent(Guid.NewGuid(), "SKU-1");
        await first.PlaceOrderAsync(schema, order, commit: true);
        await first.DisposeAsync();

        // A second process over the same database: the first one never ran a relay cycle.
        await using var restarted = await Process.StartAsync(postgres.ConnectionString, schema);
        var sink = new Deliveries();
        await using var receiver = await restarted.SubscribeAsync(sink);
        var result = await restarted.Relay.RunOnceAsync(Ct);
        await sink.WaitAsync(1);

        Assert.Equal(1, result.Sent);
        Assert.Equal(1, await CountOrdersAsync(restarted, schema));
    }

    [Fact]
    public async Task Crash_after_send_and_before_mark_resends_with_one_message_id_and_the_inbox_handles_it_once()
    {
        var (process, schema) = await StartWithOrdersTableAsync();
        await using var _ = process;
        var handled = new List<OrderPlacedEvent>();
        var sink = new Deliveries();
        var consumer = process.CreateConsumer((evt, _, _) =>
        {
            handled.Add(evt);
            return default;
        });
        await using var receiver = await process.SubscribeAsync(new ForwardingSink(consumer, sink));
        await process.PlaceOrderAsync(schema, new OrderPlacedEvent(Guid.NewGuid(), "SKU-1"), commit: true);
        process.Crashing.CrashOnNextMark = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await process.Relay.RunOnceAsync(Ct));
        await sink.WaitAsync(1);
        process.Time.Advance(TimeSpan.FromSeconds(31));
        var resent = await process.Relay.RunOnceAsync(Ct);
        await sink.WaitAsync(1);

        Assert.Equal(1, resent.Sent);
        Assert.Equal(2, sink.Ids.Length);
        Assert.Single(new HashSet<string>(sink.Ids));
        Assert.Single(handled);
    }

    [Fact]
    public async Task Publish_without_a_transaction_is_durable_in_a_transaction_of_its_own()
    {
        var (process, _) = await StartWithOrdersTableAsync();
        await using var _ = process;
        var sink = new Deliveries();
        await using var receiver = await process.SubscribeAsync(sink);

        await process.Services.GetRequiredService<IDispatcher>().PublishAsync(new OrderPlacedEvent(Guid.NewGuid(), "SKU-9"), Ct);
        var result = await process.Relay.RunOnceAsync(Ct);
        await sink.WaitAsync(1);

        Assert.Equal(1, result.Sent);
    }

    /// <summary>Records each delivery, then lets the consumer handle it.</summary>
    private sealed class ForwardingSink(IMessageSink consumer, Deliveries observed) : IMessageSink
    {
        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await consumer.OnMessageAsync(envelope, ct);
            await observed.OnMessageAsync(envelope, ct);
            return decision;
        }
    }
}
