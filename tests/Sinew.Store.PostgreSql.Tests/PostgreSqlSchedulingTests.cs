using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// Scheduled messages against a real PostgreSQL. A process restart is a second data source, service provider and relay over the
/// same schema and the same fake clock; nothing is kept in memory between them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSchedulingTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Process : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;
        private readonly NpgsqlDataSource _dataSource;

        private Process(ServiceProvider provider, NpgsqlDataSource dataSource)
        {
            _provider = provider;
            _dataSource = dataSource;
            _scope = provider.CreateAsyncScope();
            _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        }

        public IMessageScheduler Scheduler => _scope.ServiceProvider.GetRequiredService<IMessageScheduler>();

        public StoreTransactionAccessor Transactions => _scope.ServiceProvider.GetRequiredService<StoreTransactionAccessor>();

        public PostgreSqlMessageStore Store => _provider.GetRequiredService<PostgreSqlMessageStore>();

        public OutboxRelay Relay => _provider.GetRequiredService<OutboxRelay>();

        public InMemoryTransport Broker => _provider.GetRequiredService<InMemoryTransport>();

        public NpgsqlDataSource DataSource => _dataSource;

        public static async Task<Process> StartAsync(string connectionString, string schema, FakeTimeProvider time)
        {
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
            return new Process(services.BuildServiceProvider(validateScopes: true), dataSource);
        }

        public async Task<List<Guid>> ListenAsync()
        {
            var ids = new List<Guid>();
            var receiver = await Broker.CreateReceiverAsync(
                new SubscriptionDescriptor { Subscription = "test", Source = "orders", MaxInFlight = 1 }, new IdSink(ids), Ct);
            await receiver.StartAsync(Ct);
            return ids;
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
            await _dataSource.DisposeAsync();
        }
    }

    private sealed class IdSink(List<Guid> ids) : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            if (CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _))
            {
                lock (ids)
                {
                    ids.Add(header.Id);
                }
            }

            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }
    }

    private static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    private static OrderPlacedEvent Order() => new(Guid.NewGuid(), "SKU-1");

    [Fact]
    public async Task A_scheduled_message_survives_a_restart_and_is_sent_once_when_due()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        string? scheduled;
        await using (var first = await Process.StartAsync(postgres.ConnectionString, schema, time))
        {
            scheduled = (await first.Scheduler.ScheduleAsync(Order(), TimeSpan.FromHours(1), Ct)).Value;
        }

        await using var restarted = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var delivered = await restarted.ListenAsync();
        time.Advance(TimeSpan.FromMinutes(59));
        var early = await restarted.Relay.RunOnceAsync(Ct);
        time.Advance(TimeSpan.FromMinutes(1));
        var due = await restarted.Relay.RunOnceAsync(Ct);
        var again = await restarted.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, early.Sent);
        Assert.Equal(1, due.Sent);
        Assert.Equal(0, again.Sent);
        Assert.Equal(scheduled, Assert.Single(delivered).ToString("D"));
    }

    [Fact]
    public async Task A_message_scheduled_by_one_process_can_be_cancelled_by_another()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        ScheduledMessageId id;
        await using (var first = await Process.StartAsync(postgres.ConnectionString, schema, time))
        {
            id = await first.Scheduler.ScheduleAsync(Order(), TimeSpan.FromHours(1), Ct);
        }

        await using var second = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var delivered = await second.ListenAsync();
        var cancelled = await second.Scheduler.CancelScheduledAsync(id, Ct);
        time.Advance(TimeSpan.FromHours(2));
        var result = await second.Relay.RunOnceAsync(Ct);

        Assert.True(cancelled);
        Assert.Equal(0, result.Sent);
        Assert.Empty(delivered);
    }

    [Fact]
    public async Task Cancelling_after_the_relay_claimed_the_row_reports_false()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var delivered = await process.ListenAsync();
        var id = await process.Scheduler.ScheduleAsync(Order(), TimeSpan.Zero, Ct);
        await process.Relay.RunOnceAsync(Ct);

        var cancelled = await process.Scheduler.CancelScheduledAsync(id, Ct);

        Assert.False(cancelled);
        Assert.Equal(id.Value, Assert.Single(delivered).ToString("D"));
    }

    [Fact]
    public async Task Scheduling_in_the_business_transaction_commits_and_rolls_back_with_it()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var delivered = await process.ListenAsync();

        await using (var connection = await process.DataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            using var joined = process.Transactions.Use(process.Store.Join(connection, transaction));
            await process.Scheduler.ScheduleAsync(Order(), TimeSpan.Zero, Ct);

            // Rolled back with the business transaction: nothing is committed.
        }

        var kept = Order();
        await using (var connection = await process.DataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            using var joined = process.Transactions.Use(process.Store.Join(connection, transaction));
            await process.Scheduler.ScheduleAsync(kept, TimeSpan.Zero, Ct);
            await transaction.CommitAsync(Ct);
        }

        var result = await process.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, result.Sent);
        Assert.Single(delivered);
    }

    [Fact]
    public async Task A_true_cancel_answer_always_means_never_delivered_when_the_relay_races_the_cancel()
    {
        var schema = PostgresFixture.NewSchema();
        var time = Clock();
        await using var process = await Process.StartAsync(postgres.ConnectionString, schema, time);
        var delivered = await process.ListenAsync();
        var contradictions = 0;

        for (var round = 0; round < 60; round++)
        {
            var id = await process.Scheduler.ScheduleAsync(Order(), TimeSpan.Zero, Ct);
            var relayTask = Task.Run(() => process.Relay.RunOnceAsync(Ct), Ct);
            var cancelTask = Task.Run(async () => await process.Scheduler.CancelScheduledAsync(id, Ct), Ct);
            await Task.WhenAll(relayTask, cancelTask);
            var laterCycle = await process.Relay.RunOnceAsync(Ct);

            var sent = (await relayTask).Sent + laterCycle.Sent;
            if (await cancelTask == (sent == 1))
            {
                contradictions++;
            }
        }

        Assert.Equal(0, contradictions);
        Assert.Equal(delivered.Count, delivered.Distinct().Count());
    }
}
