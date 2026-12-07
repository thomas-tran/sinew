using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Sinew.Messaging;
using Sinew.Transport.InMemory;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

public sealed record SecretNote(string Text);

[JsonSerializable(typeof(SecretNote))]
internal sealed partial class SecretNoteJson : JsonSerializerContext;

/// <summary>
/// Encrypted messages through a real PostgreSQL: the stored outbox row, the bytes the relay sends and the inbox record are
/// checked as raw bytes, because "no plaintext at rest" is a claim about bytes, not about what the library returns.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlEncryptionTests(PostgresFixture postgres)
{
    private const string Secret = "PAN-4111-1111-1111-1111-not-a-real-card";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Capture : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            _channel.Writer.TryWrite(envelope);
            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }

        public async Task<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _channel.Reader.ReadAsync(guard.Token);
        }
    }

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private sealed class Shop : IAsyncDisposable
    {
        public required NpgsqlDataSource DataSource { get; init; }

        public required string Schema { get; init; }

        public required FakeTimeProvider Time { get; init; }

        public required PostgreSqlMessageStore Store { get; init; }

        public required MessageSerializer Serializer { get; init; }

        public required MessageStager Stager { get; init; }

        public required InMemoryTransport Broker { get; init; }

        public ValueTask DisposeAsync() => new(Task.WhenAll(Broker.DisposeAsync().AsTask(), DataSource.DisposeAsync().AsTask()));
    }

    private async Task<Shop> StartAsync(IMessageKeyProvider keys)
    {
        var schema = PostgresFixture.NewSchema();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        var dataSource = postgres.CreateDataSource();
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, Ct);
        var contracts = new ContractRegistryBuilder()
            .Add("billing.note-recorded", 1, SecretNoteJson.Default.SecretNote, "billing", encrypt: true)
            .Build();
        var serializer = new MessageSerializer(contracts, time, new MessageSerializerOptions { ServiceName = "billing", KeyProvider = keys });
        return new Shop
        {
            DataSource = dataSource,
            Schema = schema,
            Time = time,
            Store = new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = schema }),
            Serializer = serializer,
            Stager = new MessageStager(serializer),
            Broker = new InMemoryTransport("memory", time),
        };
    }

    private static async Task<string> StageAsync(Shop shop, SecretNote note)
    {
        await using var transaction = await shop.Store.BeginTransactionAsync(Ct);
        var id = await shop.Stager.StageAsync(transaction, note, new StageOptions { Tenant = "seller-42" }, Ct);
        await transaction.CommitAsync(Ct);
        return id;
    }

    private static async Task<(byte[] Envelope, byte[] Payload, byte[] Hash, string RowAsText)> ReadOutboxRowAsync(Shop shop)
    {
        await using var command = shop.DataSource.CreateCommand($"SELECT envelope, payload, payload_hash, o::text FROM \"{shop.Schema}\".outbox o");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var row = ((byte[])reader[0], (byte[])reader[1], (byte[])reader[2], reader.GetString(3));
        Assert.False(await reader.ReadAsync(Ct));
        return row;
    }

    private static bool ContainsSecret(ReadOnlySpan<byte> bytes) => bytes.IndexOf(Encoding.UTF8.GetBytes(Secret)) >= 0;

    [Fact]
    public async Task The_stored_outbox_row_contains_no_plaintext_in_any_column()
    {
        await using var shop = await StartAsync(new StaticMessageKeyProvider(MessageKey.Generate("k1")));

        await StageAsync(shop, new SecretNote(Secret));

        var (envelope, payload, hash, rowAsText) = await ReadOutboxRowAsync(shop);
        Assert.False(ContainsSecret(payload));
        Assert.False(ContainsSecret(envelope));
        Assert.DoesNotContain(Secret, rowAsText, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(Encoding.UTF8.GetBytes(Secret)), rowAsText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PayloadHash.Compute(payload), hash);
        Assert.Equal(Encoding.UTF8.GetByteCount("{\"text\":\"\"}") + Encoding.UTF8.GetByteCount(Secret) + CipherOverhead, payload.Length);
    }

    // Nonce 12 plus tag 16; the same constant the cipher documents.
    private const int CipherOverhead = 28;

    [Fact]
    public async Task The_bytes_the_relay_sends_equal_the_stored_ciphertext_and_the_consumer_reads_the_plaintext()
    {
        await using var shop = await StartAsync(new StaticMessageKeyProvider(MessageKey.Generate("k1")));
        var capture = new Capture();
        await using var receiver = await shop.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "billing-test", Source = "billing", MaxInFlight = 1 }, capture, Ct);
        await receiver.StartAsync(Ct);
        await StageAsync(shop, new SecretNote(Secret));
        var stored = await ReadOutboxRowAsync(shop);

        var relay = new OutboxRelay(shop.Store, shop.Broker, shop.Time, new RelayOptions { Instance = "relay-a", Shards = 1 });
        await relay.RunOnceAsync(Ct);
        var delivered = await capture.NextAsync();

        Assert.Equal(stored.Payload, delivered.Payload.ToArray());
        Assert.False(ContainsSecret(delivered.Payload.Span));
        Assert.All(delivered.Headers.Values, v => Assert.DoesNotContain(Secret, v, StringComparison.Ordinal));

        var handled = new List<SecretNote>();
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "audit" })
            .Handle<SecretNote>((note, _, _) =>
            {
                handled.Add(note);
                return default;
            });
        var decision = await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = delivered.Headers, Payload = delivered.Payload, DeliveryCount = 1, Received = new StubReceived() }, Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(new SecretNote(Secret), Assert.Single(handled));
    }

    [Fact]
    public async Task The_inbox_record_holds_the_ciphertext_hash_and_a_redelivery_is_a_duplicate()
    {
        await using var shop = await StartAsync(new StaticMessageKeyProvider(MessageKey.Generate("k1")));
        var message = await shop.Serializer.SerializeAsync(new SecretNote(Secret), ct: Ct);
        var handled = new List<SecretNote>();
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "audit" })
            .Handle<SecretNote>((note, _, _) =>
            {
                handled.Add(note);
                return default;
            });
        IncomingEnvelope Deliver(int count) =>
            new() { Headers = CloudEventsHeaders.Write(message.Header), Payload = message.Payload, DeliveryCount = count, Received = new StubReceived() };

        await consumer.OnMessageAsync(Deliver(1), Ct);
        await consumer.OnMessageAsync(Deliver(2), Ct);

        Assert.Single(handled);
        await using var command = shop.DataSource.CreateCommand($"SELECT payload_hash, i::text FROM \"{shop.Schema}\".inbox i");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(PayloadHash.Compute(message.Payload.Span), (byte[])reader[0]);
        Assert.DoesNotContain(Secret, reader.GetString(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_row_altered_in_the_database_is_rejected_as_DecryptFailed_by_the_consumer()
    {
        await using var shop = await StartAsync(new StaticMessageKeyProvider(MessageKey.Generate("k1")));
        await StageAsync(shop, new SecretNote(Secret));
        await using (var update = shop.DataSource.CreateCommand($"UPDATE \"{shop.Schema}\".outbox SET payload = set_byte(payload, 14, get_byte(payload, 14) # 1)"))
        {
            Assert.Equal(1, await update.ExecuteNonQueryAsync(Ct));
        }

        var altered = await ReadOutboxRowAsync(shop);
        Assert.True(EnvelopeFormat.TryRead(altered.Envelope, out var header, out var error), error);
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "audit" })
            .Handle<SecretNote>((_, _, _) => throw new InvalidOperationException("must not run"));

        var decision = await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = CloudEventsHeaders.Write(header), Payload = altered.Payload, DeliveryCount = 1, Received = new StubReceived() }, Ct);

        Assert.Equal(RejectReason.DecryptFailed, decision.Reason);
    }

    [Fact]
    public async Task After_rotation_a_row_staged_under_the_old_key_is_still_read_and_new_rows_use_the_new_key()
    {
        var k1 = MessageKey.Generate("k1");
        var k2 = MessageKey.Generate("k2");
        await using var shop = await StartAsync(new StaticMessageKeyProvider(k1));
        await StageAsync(shop, new SecretNote(Secret));

        var rotated = new MessageSerializer(
            new ContractRegistryBuilder().Add("billing.note-recorded", 1, SecretNoteJson.Default.SecretNote, "billing", encrypt: true).Build(),
            shop.Time,
            new MessageSerializerOptions { ServiceName = "billing", KeyProvider = new StaticMessageKeyProvider(k2, [k1]) });
        var stored = await ReadOutboxRowAsync(shop);
        Assert.True(EnvelopeFormat.TryRead(stored.Envelope, out var oldHeader, out _));
        var fresh = await rotated.SerializeAsync(new SecretNote(Secret), ct: Ct);

        Assert.Equal("k1", oldHeader.Encryption!.KeyId);
        Assert.Equal("k2", fresh.Header.Encryption!.KeyId);
        Assert.Equal(new SecretNote(Secret), (await rotated.DeserializeAsync(oldHeader, stored.Payload, Ct)).Message);
    }
}
