using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>A transport on the Azurite container plus helpers to send and listen. Disposes what it started.</summary>
internal sealed class StorageQueueHarness : IAsyncDisposable
{
    private readonly List<IReceiver> _receivers = [];

    public StorageQueueHarness(AzuriteFixture azurite, Action<AzureStorageQueuesOptions>? configure = null, System.Diagnostics.Metrics.IMeterFactory? meterFactory = null)
    {
        Azurite = azurite;
        var options = new AzureStorageQueuesOptions
        {
            // Short, so redelivery and renewal cases finish in seconds. The service accepts whole seconds from 1.
            VisibilityTimeout = TimeSpan.FromSeconds(3),
            MaxLeaseRenewal = TimeSpan.FromMinutes(1),
            MinPollInterval = TimeSpan.FromMilliseconds(50),
            MaxPollInterval = TimeSpan.FromMilliseconds(250),
        };
        configure?.Invoke(options);
        Options = options;
        Transport = new AzureStorageQueuesTransport("queues", o => new QueueServiceClient(azurite.ConnectionString, o), options, meterFactory: meterFactory);
    }

    public AzuriteFixture Azurite { get; }

    public AzureStorageQueuesOptions Options { get; }

    public AzureStorageQueuesTransport Transport { get; }

    public async Task<ITransportSender> SenderAsync(string queue) =>
        await Transport.CreateSenderAsync(new SenderDescriptor { Route = queue, Destination = queue }, CancellationToken.None);

    public async Task SendAsync(string queue, params OutgoingEnvelope[] batch) =>
        await (await SenderAsync(queue)).SendBatchAsync(batch, CancellationToken.None);

    public async Task<Listener> ListenAsync(
        string queue, Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1, AzureStorageQueuesTransport? transport = null)
    {
        var listener = new Listener(decide);
        var receiver = await (transport ?? Transport).CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "test", Source = queue, MaxInFlight = maxInFlight }, listener, CancellationToken.None);
        _receivers.Add(receiver);
        listener.Receiver = receiver;
        await receiver.StartAsync(CancellationToken.None);
        return listener;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        await Transport.DisposeAsync();
    }

    public static string NewId() => Guid.CreateVersion7().ToString("D");

    public static OutgoingEnvelope Envelope(string id, byte[]? payload = null, DateTimeOffset? deliverAt = null, string? orderingKey = null)
    {
        var header = new EnvelopeHeader
        {
            Id = id,
            Source = "/services/orders",
            Contract = new ContractKey("orders.order-placed", 1),
            Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, TimeSpan.Zero),
            ContentType = "application/octet-stream",
            OrderingKey = orderingKey,
        };
        return new OutgoingEnvelope(
            id, header.Contract.Name, header.Source, null, orderingKey, null, deliverAt, null, header.ContentType,
            CloudEventsHeaders.Write(header), payload ?? [1, 2, 3]);
    }

    public static string IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : string.Empty;

    /// <summary>Records deliveries and settles through a script. Waiting reads use a 30 second guard so a failure ends the test.</summary>
    internal sealed class Listener(Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide) : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
        private readonly List<IncomingEnvelope> _all = [];
        private int _active;
        private int _peak;

        public IReceiver Receiver { get; set; } = null!;

        public IncomingEnvelope[] Deliveries
        {
            get
            {
                lock (_all)
                {
                    return _all.ToArray();
                }
            }
        }

        /// <summary>The most handlers that ran at the same time.</summary>
        public int PeakConcurrency => Volatile.Read(ref _peak);

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _active);
            int peak;
            while ((peak = Volatile.Read(ref _peak)) < active && Interlocked.CompareExchange(ref _peak, active, peak) != peak)
            {
            }

            try
            {
                lock (_all)
                {
                    _all.Add(envelope);
                }

                _channel.Writer.TryWrite(envelope);
                return decide is null ? SettlementDecision.Complete : await decide(envelope, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async Task<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _channel.Reader.ReadAsync(guard.Token);
        }

        public async Task<List<IncomingEnvelope>> NextAsync(int count)
        {
            var list = new List<IncomingEnvelope>();
            for (var i = 0; i < count; i++)
            {
                list.Add(await NextAsync());
            }

            return list;
        }

        /// <summary>True when a delivery arrives within <paramref name="window"/>. Real time: the broker's clock is the subject of the test.</summary>
        public async Task<bool> ReceivesWithinAsync(TimeSpan window)
        {
            using var guard = new CancellationTokenSource(window);
            try
            {
                await _channel.Reader.WaitToReadAsync(guard.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public string[] Ids => Deliveries.Select(IdOf).ToArray();
    }
}
